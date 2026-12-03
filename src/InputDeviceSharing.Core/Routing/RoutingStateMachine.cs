using System.Diagnostics.CodeAnalysis;
using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Core.Topology;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Core.Routing;

/// <summary>
/// ホスト PC の接続ピアとフォーカス遷移を管理する純粋状態機械。
/// 複数ピア構成（1→N）を前提として <see cref="PeerId"/> ベースで状態を管理する。
/// </summary>
public sealed class RoutingStateMachine
{
    private readonly List<PeerLinkConfig> _peerLinks;
    private readonly Dictionary<PeerId, PeerLinkConfig> _linksByPeer;
    private readonly HashSet<PeerId> _connectedPeers = [];

    public RoutingStateMachine(PeerLinkConfig peerLink)
        : this([peerLink ?? throw new ArgumentNullException(nameof(peerLink))])
    {
    }

    public RoutingStateMachine(IReadOnlyList<PeerLinkConfig> peerLinks)
    {
        ArgumentNullException.ThrowIfNull(peerLinks);

        _peerLinks = new List<PeerLinkConfig>(peerLinks.Count);
        _linksByPeer = new Dictionary<PeerId, PeerLinkConfig>(peerLinks.Count);
        var usedEdges = new HashSet<ScreenEdge>();

        for (var i = 0; i < peerLinks.Count; i++)
        {
            var link = peerLinks[i] ?? throw new ArgumentException("PeerLinkConfig に null は指定できません。", nameof(peerLinks));
            if (!link.PeerId.IsValid)
            {
                throw new ArgumentException("有効な PeerId を指定してください。", nameof(peerLinks));
            }

            if (!_linksByPeer.TryAdd(link.PeerId, link))
            {
                throw new ArgumentException($"PeerId '{link.PeerId}' が重複しています。", nameof(peerLinks));
            }

            if (!usedEdges.Add(link.ExitEdgeFromHost))
            {
                throw new ArgumentException($"ExitEdgeFromHost '{link.ExitEdgeFromHost}' が重複しています。", nameof(peerLinks));
            }

            _peerLinks.Add(link);
        }
    }

    public RoutingState State { get; private set; } = RoutingState.Disconnected;

    public PeerId? ActiveRemotePeerId { get; private set; }

    public IReadOnlyCollection<PeerId> ConnectedPeers => _connectedPeers;

    public bool IsPeerConnected(PeerId peerId) => _connectedPeers.Contains(peerId);

    public bool TryGetPeerLink(PeerId peerId, [NotNullWhen(true)] out PeerLinkConfig? config) =>
        _linksByPeer.TryGetValue(peerId, out config);

    public void OnPeerConnected(PeerId peerId)
    {
        if (!peerId.IsValid)
        {
            throw new ArgumentException("有効な PeerId を指定してください。", nameof(peerId));
        }

        _connectedPeers.Add(peerId);
        if (State == RoutingState.Disconnected)
        {
            State = RoutingState.LocalActive;
        }
    }

    /// <summary>
    /// ピア切断を反映する。フォーカス中のピアが切断された場合はローカル入力抑止を解除する必要があるため true を返す。
    /// </summary>
    public bool OnPeerDisconnected(PeerId peerId)
    {
        _connectedPeers.Remove(peerId);

        if (State == RoutingState.RemoteActive && ActiveRemotePeerId == peerId)
        {
            ActiveRemotePeerId = null;
            State = _connectedPeers.Count > 0 ? RoutingState.LocalActive : RoutingState.Disconnected;
            return true;
        }

        if (_connectedPeers.Count == 0)
        {
            ActiveRemotePeerId = null;
            State = RoutingState.Disconnected;
        }

        return false;
    }

    /// <summary>
    /// ホスト側のローカルカーソル移動を評価し、接続済みピアの境界に到達した場合は
    /// <see cref="RoutingState.RemoteActive"/> へ遷移して <see cref="FocusEnterMessage"/> を生成する。
    /// </summary>
    public bool TryHandleLocalCursorMove(
        PointInt cursor,
        IReadOnlyList<MonitorRect> hostMonitors,
        [NotNullWhen(true)] out FocusEnterMessage? enterMessage)
    {
        ArgumentNullException.ThrowIfNull(hostMonitors);

        enterMessage = null;
        if (State != RoutingState.LocalActive || hostMonitors.Count == 0)
        {
            return false;
        }

        for (var i = 0; i < _peerLinks.Count; i++)
        {
            var link = _peerLinks[i];
            if (!_connectedPeers.Contains(link.PeerId))
            {
                continue;
            }

            if (DisplayTopologyMapper.TryDetectEdgeExit(hostMonitors, link.ExitEdgeFromHost, cursor, out var normalizedPosition))
            {
                State = RoutingState.RemoteActive;
                ActiveRemotePeerId = link.PeerId;
                enterMessage = new FocusEnterMessage(
                    link.PeerId,
                    DisplayTopologyMapper.OppositeEdge(link.ExitEdgeFromHost),
                    normalizedPosition);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 子 PC からの <see cref="FocusReturnMessage"/> を処理し、<see cref="RoutingState.LocalActive"/> へ復帰する。
    /// </summary>
    public bool HandleFocusReturn(
        FocusReturnMessage message,
        IReadOnlyList<MonitorRect> hostMonitors,
        out PointInt returnCursorPosition)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(hostMonitors);

        returnCursorPosition = default;
        if (State != RoutingState.RemoteActive || ActiveRemotePeerId != message.SourcePeerId)
        {
            return false;
        }

        if (!_linksByPeer.TryGetValue(message.SourcePeerId, out var link))
        {
            return false;
        }

        returnCursorPosition = DisplayTopologyMapper.MapEntryPosition(
            hostMonitors,
            link.ExitEdgeFromHost,
            message.NormalizedPosition);

        ActiveRemotePeerId = null;
        State = _connectedPeers.Count > 0 ? RoutingState.LocalActive : RoutingState.Disconnected;
        return true;
    }

    /// <summary>
    /// 緊急復帰ホットキー押下時に即座にローカル操作へ復帰し、直前にフォーカスしていたリモートピア ID を返す。
    /// </summary>
    public PeerId? TriggerEmergencyReturn()
    {
        var previousActivePeer = ActiveRemotePeerId;
        ActiveRemotePeerId = null;
        State = _connectedPeers.Count > 0 ? RoutingState.LocalActive : RoutingState.Disconnected;
        return previousActivePeer;
    }
}
