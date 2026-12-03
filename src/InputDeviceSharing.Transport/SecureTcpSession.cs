using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Transport;

/// <summary>
/// PSK-ECDH 相互認証および AES-256-GCM 暗号化済みの TCP トランスポートセッション。
/// ハートビート監視（自動 Ping 送信・Pong 応答・タイムアウト切断）とスレッドセーフな送信を提供する。
/// </summary>
public sealed class SecureTcpSession : ITransportSession
{
    private readonly TcpClient _tcpClient;
    private readonly NetworkStream _stream;
    private readonly AesGcmFrameCipher _cipher;
    private readonly TransportOptions _options;
    private readonly byte[] _udpMediaKey;

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _sessionCts = new();
    private readonly Channel<ProtocolMessage> _incomingChannel;

    private readonly Task _receiveLoopTask;
    private readonly Task _heartbeatLoopTask;

    private long _lastReceivedTimestamp;
    private int _isConnected = 1;
    private int _disconnectedRaised;
    private int _disposed;

    public PeerId LocalPeerId { get; }
    public PeerId RemotePeerId { get; }
    public uint SessionId { get; }
    public IPAddress? RemoteAddress { get; }

    public bool IsConnected => Volatile.Read(ref _isConnected) != 0;

    public event Action<string>? Disconnected;

    internal SecureTcpSession(
        TcpClient tcpClient,
        NetworkStream stream,
        HandshakeResult handshake,
        bool isServer,
        TransportOptions options)
    {
        ArgumentNullException.ThrowIfNull(tcpClient);
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(handshake);
        ArgumentNullException.ThrowIfNull(options);

        _tcpClient = tcpClient;
        _stream = stream;
        _options = options;

        LocalPeerId = handshake.LocalPeerId;
        RemotePeerId = handshake.RemotePeerId;
        SessionId = handshake.SessionId;
        var remoteAddress = (_tcpClient.Client.RemoteEndPoint as IPEndPoint)?.Address;
        RemoteAddress = remoteAddress is { IsIPv4MappedToIPv6: true }
            ? remoteAddress.MapToIPv4()
            : remoteAddress;

        _udpMediaKey = handshake.KeyUdpMedia.ToArray();

        _cipher = isServer
            ? new AesGcmFrameCipher(
                sendKey: handshake.KeyTcpS2C,
                receiveKey: handshake.KeyTcpC2S,
                sendDirectionPrefix: AesGcmFrameCipher.ServerToClientDirection,
                receiveDirectionPrefix: AesGcmFrameCipher.ClientToServerDirection)
            : new AesGcmFrameCipher(
                sendKey: handshake.KeyTcpC2S,
                receiveKey: handshake.KeyTcpS2C,
                sendDirectionPrefix: AesGcmFrameCipher.ClientToServerDirection,
                receiveDirectionPrefix: AesGcmFrameCipher.ServerToClientDirection);

        _incomingChannel = Channel.CreateUnbounded<ProtocolMessage>(new UnboundedChannelOptions
        {
            SingleWriter = true,
            SingleReader = false,
            AllowSynchronousContinuations = false,
        });

        _lastReceivedTimestamp = Stopwatch.GetTimestamp();

        _receiveLoopTask = Task.Run(ReceiveLoopAsync);
        _heartbeatLoopTask = Task.Run(HeartbeatLoopAsync);
    }

    /// <summary>
    /// 導出済みの UDP メディア用 AES-256 鍵を指定バッファへコピーする。
    /// </summary>
    public void CopyUdpMediaKey(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (destination.Length < _udpMediaKey.Length)
        {
            throw new ArgumentException(
                $"出力バッファが不足しています。必要={_udpMediaKey.Length}B, 指定={destination.Length}B",
                nameof(destination));
        }

        _udpMediaKey.CopyTo(destination);
    }

    public async Task SendAsync(ProtocolMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (!IsConnected)
        {
            throw new IOException("トランスポートセッションは切断されています。");
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _sessionCts.Token);
        try
        {
            await SendCoreAsync(message, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new IOException("トランスポートセッションは切断されています。");
        }
        catch (IOException)
        {
            TriggerDisconnect("Connection lost during send.");
            throw;
        }
    }

    public async IAsyncEnumerable<ProtocolMessage> ReceiveAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await foreach (var message in _incomingChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return message;
        }
    }

    private async Task SendCoreAsync(ProtocolMessage message, CancellationToken cancellationToken)
    {
        var plaintextLength = ProtocolMessageCodec.GetEncodedLength(message);
        var encryptedLength = AesGcmFrameCipher.GetEncryptedFrameLength(plaintextLength);

        var plaintextBuffer = ArrayPool<byte>.Shared.Rent(plaintextLength);
        var encryptedBuffer = ArrayPool<byte>.Shared.Rent(encryptedLength);
        try
        {
            var writtenPlaintext = ProtocolMessageCodec.Serialize(message, plaintextBuffer.AsSpan(0, plaintextLength));

            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                if (!IsConnected)
                {
                    throw new IOException("トランスポートセッションは切断されています。");
                }

                var writtenEncrypted = _cipher.EncryptFrame(
                    plaintextBuffer.AsSpan(0, writtenPlaintext),
                    encryptedBuffer.AsSpan(0, encryptedLength));

                await _stream.WriteAsync(encryptedBuffer.AsMemory(0, writtenEncrypted), cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(plaintextBuffer, clearArray: true);
            ArrayPool<byte>.Shared.Return(encryptedBuffer, clearArray: false);
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var ct = _sessionCts.Token;
        var lengthPrefix = new byte[AesGcmFrameCipher.LengthPrefixSize];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var hasFrame = await TryReadFrameLengthPrefixAsync(_stream, lengthPrefix, ct).ConfigureAwait(false);
                if (!hasFrame)
                {
                    TriggerDisconnect("Remote peer closed connection.");
                    return;
                }

                var bodyLength = BinaryPrimitives.ReadInt32BigEndian(lengthPrefix);
                _cipher.ValidateFrameBodyLength(bodyLength);

                var plaintextLength = AesGcmFrameCipher.GetPlaintextLengthFromFrameBody(bodyLength);
                var encryptedBody = ArrayPool<byte>.Shared.Rent(bodyLength);
                var plaintextBuffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, plaintextLength));

                ProtocolMessage message;
                try
                {
                    await _stream.ReadExactlyAsync(encryptedBody.AsMemory(0, bodyLength), ct).ConfigureAwait(false);

                    var decryptedLength = _cipher.DecryptFrameBody(
                        encryptedBody.AsSpan(0, bodyLength),
                        plaintextBuffer.AsSpan(0, plaintextLength));

                    message = ProtocolMessageCodec.Deserialize(plaintextBuffer.AsSpan(0, decryptedLength));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(encryptedBody, clearArray: false);
                    ArrayPool<byte>.Shared.Return(plaintextBuffer, clearArray: true);
                }

                Interlocked.Exchange(ref _lastReceivedTimestamp, Stopwatch.GetTimestamp());

                if (message is HeartbeatPingMessage ping)
                {
                    await SendCoreAsync(new HeartbeatPongMessage(ping.TimestampUnixMs), ct).ConfigureAwait(false);
                    continue;
                }

                if (message is HeartbeatPongMessage)
                {
                    continue;
                }

                _incomingChannel.Writer.TryWrite(message);
            }
        }
        catch (CryptographicException ex)
        {
            TriggerDisconnect("Cryptographic verification failed.", ex);
        }
        catch (InvalidDataException ex)
        {
            TriggerDisconnect("Invalid protocol payload.", ex);
        }
        catch (EndOfStreamException)
        {
            TriggerDisconnect("Remote peer closed connection.");
        }
        catch (IOException)
        {
            TriggerDisconnect("Connection lost.");
        }
        catch (OperationCanceledException)
        {
            // セッション終了または切断処理によるキャンセル
        }
        catch (ObjectDisposedException)
        {
            // DisposeAsync によるストリームクローズ
        }
    }

    private async Task HeartbeatLoopAsync()
    {
        var ct = _sessionCts.Token;
        var interval = _options.HeartbeatInterval;
        var timeout = _options.HeartbeatTimeout;
        var nextPingDue = DateTime.UtcNow + interval;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var lastReceived = Interlocked.Read(ref _lastReceivedTimestamp);
                var elapsedSinceLastReceive = Stopwatch.GetElapsedTime(lastReceived);
                if (elapsedSinceLastReceive >= timeout)
                {
                    TriggerDisconnect("Heartbeat timeout");
                    return;
                }

                var nowUtc = DateTime.UtcNow;
                if (nowUtc >= nextPingDue)
                {
                    var ping = new HeartbeatPingMessage(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    await SendCoreAsync(ping, ct).ConfigureAwait(false);
                    nextPingDue = DateTime.UtcNow + interval;
                    continue;
                }

                var remainingUntilPing = nextPingDue - nowUtc;
                var remainingUntilTimeout = timeout - elapsedSinceLastReceive;
                var delay = remainingUntilPing < remainingUntilTimeout
                    ? remainingUntilPing
                    : remainingUntilTimeout;

                if (delay < TimeSpan.FromMilliseconds(5))
                {
                    delay = TimeSpan.FromMilliseconds(5);
                }

                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // セッション終了または切断処理によるキャンセル
        }
        catch (ObjectDisposedException)
        {
            // DisposeAsync による終了
        }
        catch (IOException)
        {
            TriggerDisconnect("Heartbeat send failed.");
        }
    }

    private static async Task<bool> TryReadFrameLengthPrefixAsync(
        Stream stream,
        byte[] buffer,
        CancellationToken cancellationToken)
    {
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                if (totalRead == 0)
                {
                    return false;
                }

                throw new EndOfStreamException("フレーム長ヘッダの受信途中でストリームが終了しました。");
            }

            totalRead += read;
        }

        return true;
    }

    private void TriggerDisconnect(string reason, Exception? channelException = null)
    {
        if (Interlocked.Exchange(ref _disconnectedRaised, 1) != 0)
        {
            return;
        }

        Volatile.Write(ref _isConnected, 0);
        _incomingChannel.Writer.TryComplete(channelException);

        try
        {
            _sessionCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        CloseSocketSilently();

        if (Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                Disconnected?.Invoke(reason);
            }
            catch
            {
                // イベント購読側の例外でバックグラウンドループをクラッシュさせない
            }
        }
    }

    private void CloseSocketSilently()
    {
        try
        {
            _tcpClient.Close();
        }
        catch
        {
            // クローズ時の例外は無視する
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Volatile.Write(ref _isConnected, 0);
        Interlocked.Exchange(ref _disconnectedRaised, 1);
        _incomingChannel.Writer.TryComplete();

        try
        {
            await _sessionCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        CloseSocketSilently();

        try
        {
            await Task.WhenAll(_receiveLoopTask, _heartbeatLoopTask).ConfigureAwait(false);
        }
        catch
        {
            // バックグラウンドループ終了時のキャンセル・IO 例外は無視する
        }

        _stream.Dispose();
        _tcpClient.Dispose();
        _cipher.Dispose();
        _sendLock.Dispose();
        _sessionCts.Dispose();
        CryptographicOperations.ZeroMemory(_udpMediaKey);
    }
}
