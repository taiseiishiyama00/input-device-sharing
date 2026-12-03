using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Transport;

/// <summary>
/// PSK-ECDH 相互認証と AES-256-GCM 暗号化セッションを受け付ける TCP サーバー。
/// ポート 0 を指定した場合は OS 割り当てのエフェメラルポートを <see cref="BoundPort"/> で取得できる。
/// </summary>
public sealed class SecureTcpServer : ITransportServer
{
    private readonly TcpListener _listener;
    private readonly string _preSharedKey;
    private readonly PeerId _localPeerId;
    private readonly TransportOptions _options;
    private int _disposed;

    public int BoundPort { get; }

    public SecureTcpServer(
        IPAddress bindAddress,
        int port,
        string preSharedKey,
        PeerId localPeerId,
        TransportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        ArgumentException.ThrowIfNullOrWhiteSpace(preSharedKey);

        if (port is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), "ポート番号は 0〜65535 の範囲で指定してください。");
        }

        if (!localPeerId.IsValid)
        {
            throw new ArgumentException("LocalPeerId が空または空白です。", nameof(localPeerId));
        }

        var resolvedOptions = options ?? new TransportOptions();
        resolvedOptions.Validate();
        if (resolvedOptions.HandshakeTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "HandshakeTimeout は正の値である必要があります。");
        }

        _preSharedKey = preSharedKey;
        _localPeerId = localPeerId;
        _options = resolvedOptions;

        _listener = new TcpListener(bindAddress, port);
        _listener.Start();
        BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    public async Task<ITransportSession> AcceptSessionAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var tcpClient = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            tcpClient.NoDelay = true;
            var stream = tcpClient.GetStream();

            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handshakeCts.CancelAfter(_options.HandshakeTimeout);

            HandshakeResult handshake;
            try
            {
                handshake = await PskEcdhHandshake.RunServerAsync(
                    stream,
                    _preSharedKey,
                    _localPeerId,
                    handshakeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new AuthenticationException("ハンドシェイクがタイムアウトしました。");
            }

            using (handshake)
            {
                return new SecureTcpSession(tcpClient, stream, handshake, isServer: true, _options);
            }
        }
        catch
        {
            tcpClient.Dispose();
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        _listener.Stop();
        _listener.Dispose();
        return ValueTask.CompletedTask;
    }
}
