using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Transport;

/// <summary>
/// PSK-ECDH 相互認証および AES-256-GCM 暗号化済みのピア間トランスポートセッション。
/// </summary>
public interface ITransportSession : IAsyncDisposable
{
    PeerId LocalPeerId { get; }
    PeerId RemotePeerId { get; }
    uint SessionId { get; }
    bool IsConnected { get; }

    event Action<string>? Disconnected;

    Task SendAsync(ProtocolMessage message, CancellationToken cancellationToken = default);
    IAsyncEnumerable<ProtocolMessage> ReceiveAsync(CancellationToken cancellationToken = default);
}

public interface ITransportServer : IAsyncDisposable
{
    int BoundPort { get; }
    Task<ITransportSession> AcceptSessionAsync(CancellationToken cancellationToken = default);
}

public interface ITransportClient
{
    Task<ITransportSession> ConnectAsync(
        string host,
        int port,
        string preSharedKey,
        PeerId localPeerId,
        CancellationToken cancellationToken = default);
}
