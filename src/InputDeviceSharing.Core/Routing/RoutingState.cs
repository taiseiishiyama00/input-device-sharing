using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Core.Routing;

/// <summary>
/// ホスト PC における入力ルーティング状態。
/// </summary>
public enum RoutingState
{
    Disconnected = 0,
    LocalActive = 1,
    RemoteActive = 2,
}

/// <summary>
/// ホスト PC の画面端と接続先ピアとの対応付け設定。
/// 将来の 1→N 複数子 PC 構成でも配列としてそのまま拡張可能。
/// </summary>
public sealed record PeerLinkConfig(PeerId PeerId, ScreenEdge ExitEdgeFromHost);
