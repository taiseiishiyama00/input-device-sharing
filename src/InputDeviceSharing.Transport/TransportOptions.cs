using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Transport;

/// <summary>
/// トランスポート層の接続・ハートビート設定。
/// </summary>
public sealed record TransportOptions
{
    public int Port { get; init; } = ProtocolConstants.DefaultPort;
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan HeartbeatTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public void Validate()
    {
        if (Port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(Port), "ポート番号は 1〜65535 の範囲で指定してください。");
        }

        if (HeartbeatInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(HeartbeatInterval), "HeartbeatInterval は正の値である必要があります。");
        }

        if (HeartbeatTimeout <= HeartbeatInterval)
        {
            throw new ArgumentOutOfRangeException(nameof(HeartbeatTimeout), "HeartbeatTimeout は HeartbeatInterval より大きい必要があります。");
        }
    }
}
