using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Transport;

/// <summary>
/// 受信・復号済みのメディアデータグラム（音声・将来映像の汎用エンベロープ）。
/// </summary>
public readonly record struct ReceivedMediaPacket(
    MediaFrameHeader Header,
    ReadOnlyMemory<byte> Payload);

/// <summary>
/// AES-256-GCM 暗号化済みの低遅延メディアストリーム（UDP）送受信インターフェース。
/// </summary>
public interface IMediaTransport : IAsyncDisposable
{
    int BoundPort { get; }

    Task SendFrameAsync(
        MediaFrameHeader header,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<ReceivedMediaPacket> ReceiveFramesAsync(
        CancellationToken cancellationToken = default);
}
