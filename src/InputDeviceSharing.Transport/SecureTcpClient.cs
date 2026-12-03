using System.Net.Sockets;
using System.Security.Authentication;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Transport;

/// <summary>
/// PSK-ECDH 相互認証と AES-256-GCM 暗号化セッションを確立する TCP クライアント。
/// </summary>
public sealed class SecureTcpClient : ITransportClient
{
    private readonly TransportOptions _options;

    public SecureTcpClient(TransportOptions? options = null)
    {
        var resolvedOptions = options ?? new TransportOptions();
        resolvedOptions.Validate();
        if (resolvedOptions.HandshakeTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "HandshakeTimeout は正の値である必要があります。");
        }

        _options = resolvedOptions;
    }

    public async Task<ITransportSession> ConnectAsync(
        string host,
        int port,
        string preSharedKey,
        PeerId localPeerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(preSharedKey);

        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), "ポート番号は 1〜65535 の範囲で指定してください。");
        }

        if (!localPeerId.IsValid)
        {
            throw new ArgumentException("LocalPeerId が空または空白です。", nameof(localPeerId));
        }

        var tcpClient = new TcpClient { NoDelay = true };
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(_options.HandshakeTimeout);

            try
            {
                await tcpClient.ConnectAsync(host, port, connectCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"ホスト {host}:{port} への接続がタイムアウトしました。");
            }

            tcpClient.NoDelay = true;
            var stream = tcpClient.GetStream();

            HandshakeResult handshake;
            try
            {
                handshake = await PskEcdhHandshake.RunClientAsync(
                    stream,
                    preSharedKey,
                    localPeerId,
                    connectCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new AuthenticationException("ハンドシェイクがタイムアウトしました。");
            }

            using (handshake)
            {
                return new SecureTcpSession(tcpClient, stream, handshake, isServer: false, _options);
            }
        }
        catch
        {
            tcpClient.Dispose();
            throw;
        }
    }
}
