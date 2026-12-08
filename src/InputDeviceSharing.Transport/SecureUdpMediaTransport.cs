using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Transport;

/// <summary>
/// AES-256-GCM 暗号化とスライディングウィンドウ・リプレイ検知を備えた UDP メディアトランスポート。
/// 改ざん・不正セッション・リプレイなどの不正データグラムは例外を出さずに破棄し、
/// <see cref="DroppedInvalidPacketCount"/> を加算する。
/// </summary>
public sealed class SecureUdpMediaTransport : IMediaTransport
{
    private const int SioUdpConnReset = -1744830452;

    private readonly UdpClient _udpClient;
    private readonly AesGcmMediaPacketCipher _cipher;
    private readonly IPEndPoint? _remoteEndPoint;
    private readonly CancellationTokenSource _disposeCts = new();
    private long _droppedInvalidPacketCount;
    private long _transientSocketErrorCount;
    private int _disposed;

    public int BoundPort { get; }
    public IPEndPoint? RemoteEndPoint => _remoteEndPoint;
    public long DroppedInvalidPacketCount => Interlocked.Read(ref _droppedInvalidPacketCount);
    public long TransientSocketErrorCount => Interlocked.Read(ref _transientSocketErrorCount);

    public SecureUdpMediaTransport(
        IPAddress bindAddress,
        int bindPort,
        uint sessionId,
        ReadOnlySpan<byte> udpMediaKey,
        IPEndPoint? remoteEndPoint = null)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        if (bindPort is < IPEndPoint.MinPort or > IPEndPoint.MaxPort)
        {
            throw new ArgumentOutOfRangeException(
                nameof(bindPort),
                $"バインドポートは {IPEndPoint.MinPort}..{IPEndPoint.MaxPort} の範囲で指定してください。");
        }

        _remoteEndPoint = remoteEndPoint;
        _cipher = new AesGcmMediaPacketCipher(sessionId, udpMediaKey);

        try
        {
            _udpClient = new UdpClient(new IPEndPoint(bindAddress, bindPort));
            DisableUdpConnResetOnWindows(_udpClient);
            BoundPort = ((IPEndPoint)_udpClient.Client.LocalEndPoint!).Port;
        }
        catch
        {
            _cipher.Dispose();
            _disposeCts.Dispose();
            throw;
        }
    }

    public async Task SendFrameAsync(
        MediaFrameHeader header,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (_remoteEndPoint is null)
        {
            throw new InvalidOperationException("送信先 RemoteEndPoint が設定されていないため UDP フレームを送信できません。");
        }

        var encryptedLength = AesGcmMediaPacketCipher.GetEncryptedPacketLength(payload.Length);
        var buffer = ArrayPool<byte>.Shared.Rent(encryptedLength);
        try
        {
            var written = _cipher.EncryptPacket(in header, payload.Span, buffer.AsSpan(0, encryptedLength));
            await _udpClient.SendAsync(buffer.AsMemory(0, written), _remoteEndPoint, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: false);
        }
    }

    public async IAsyncEnumerable<ReceivedMediaPacket> ReceiveFramesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        var ct = linkedCts.Token;

        var decryptBuffer = ArrayPool<byte>.Shared.Rent(_cipher.MaxPayloadBytes);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                UdpReceiveResult result;
                try
                {
                    result = await _udpClient.ReceiveAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    yield break;
                }
                catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
                {
                    yield break;
                }
                catch (SocketException) when (Volatile.Read(ref _disposed) != 0 || _disposeCts.IsCancellationRequested || cancellationToken.IsCancellationRequested)
                {
                    yield break;
                }
                catch (SocketException ex) when (IsTransientReceiveSocketError(ex.SocketErrorCode))
                {
                    Interlocked.Increment(ref _transientSocketErrorCount);
                    if (ex.SocketErrorCode is not (SocketError.ConnectionReset or SocketError.MessageSize))
                    {
                        try
                        {
                            await Task.Delay(50, ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                        {
                            yield break;
                        }
                    }

                    continue;
                }

                bool decrypted;
                MediaFrameHeader header;
                int plaintextLength;
                try
                {
                    decrypted = _cipher.TryDecryptPacket(result.Buffer, out header, decryptBuffer, out plaintextLength);
                }
                catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
                {
                    yield break;
                }

                if (!decrypted)
                {
                    Interlocked.Increment(ref _droppedInvalidPacketCount);
                    continue;
                }

                var payloadCopy = plaintextLength == 0
                    ? []
                    : decryptBuffer.AsSpan(0, plaintextLength).ToArray();

                yield return new ReceivedMediaPacket(header, payloadCopy);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(decryptBuffer, clearArray: true);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await _disposeCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            _udpClient.Close();
        }
        catch
        {
            // ソケットクローズ時の例外は無視する
        }

        _udpClient.Dispose();
        _cipher.Dispose();
        _disposeCts.Dispose();
    }

    private static void DisableUdpConnResetOnWindows(UdpClient udpClient)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            // Windows の UDP ソケットは ICMP Port Unreachable で ReceiveAsync に WSAECONNRESET を返すため無効化する
            udpClient.Client.IOControl((IOControlCode)SioUdpConnReset, [0, 0, 0, 0], null);
        }
        catch
        {
        }
    }

    internal static bool IsTransientReceiveSocketError(SocketError error) => error is
        SocketError.ConnectionReset or
        SocketError.MessageSize or
        SocketError.NetworkReset or
        SocketError.NetworkUnreachable or
        SocketError.HostUnreachable or
        SocketError.TimedOut or
        SocketError.Interrupted or
        SocketError.WouldBlock or
        SocketError.TryAgain;
}
