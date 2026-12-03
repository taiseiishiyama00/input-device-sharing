using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Core.Routing;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Core.Tests;

public sealed class RoutingStateMachineTests
{
    private static readonly IReadOnlyList<MonitorRect> HostMonitors =
    [
        new MonitorRect(Left: 0, Top: 0, Right: 1920, Bottom: 1080, IsPrimary: true),
    ];

    private static readonly PeerId ClientRight = new("client-right");
    private static readonly PeerId ClientLeft = new("client-left");

    [Fact]
    public void InitialState_IsDisconnected_AndPeerConnectTransitionsToLocalActive()
    {
        var sm = new RoutingStateMachine(new PeerLinkConfig(ClientRight, ScreenEdge.Right));

        Assert.Equal(RoutingState.Disconnected, sm.State);
        Assert.Null(sm.ActiveRemotePeerId);

        sm.OnPeerConnected(ClientRight);

        Assert.Equal(RoutingState.LocalActive, sm.State);
        Assert.Null(sm.ActiveRemotePeerId);
        Assert.True(sm.IsPeerConnected(ClientRight));
    }

    [Fact]
    public void MultiPeerRouting_TransitionsToCorrectPeerByEdge_AndReturnsCleanly()
    {
        var sm = new RoutingStateMachine(
        [
            new PeerLinkConfig(ClientRight, ScreenEdge.Right),
            new PeerLinkConfig(ClientLeft, ScreenEdge.Left),
        ]);

        sm.OnPeerConnected(ClientRight);
        sm.OnPeerConnected(ClientLeft);

        // 右端離脱 -> ClientRight の Left 辺へ進入
        Assert.True(sm.TryHandleLocalCursorMove(new PointInt(1919, 540), HostMonitors, out var enterRight));
        Assert.Equal(RoutingState.RemoteActive, sm.State);
        Assert.Equal(ClientRight, sm.ActiveRemotePeerId);
        Assert.Equal(ClientRight, enterRight.TargetPeerId);
        Assert.Equal(ScreenEdge.Left, enterRight.EntryEdge);
        Assert.InRange(enterRight.NormalizedPosition, 0.49, 0.51);

        // 別のピアからの不正な FocusReturn は無視される
        Assert.False(sm.HandleFocusReturn(new FocusReturnMessage(ClientLeft, ScreenEdge.Right, 0.5), HostMonitors, out _));
        Assert.Equal(RoutingState.RemoteActive, sm.State);

        // ClientRight からの復帰 -> ホスト右端 (1907, 540) へ戻る（insetPixels=12）
        Assert.True(sm.HandleFocusReturn(new FocusReturnMessage(ClientRight, ScreenEdge.Left, 0.5), HostMonitors, out var returnRightPos));
        Assert.Equal(RoutingState.LocalActive, sm.State);
        Assert.Null(sm.ActiveRemotePeerId);
        Assert.Equal(new PointInt(1907, 540), returnRightPos);

        // 左端離脱 -> ClientLeft の Right 辺へ進入
        Assert.True(sm.TryHandleLocalCursorMove(new PointInt(0, 270), HostMonitors, out var enterLeft));
        Assert.Equal(RoutingState.RemoteActive, sm.State);
        Assert.Equal(ClientLeft, sm.ActiveRemotePeerId);
        Assert.Equal(ClientLeft, enterLeft.TargetPeerId);
        Assert.Equal(ScreenEdge.Right, enterLeft.EntryEdge);
        Assert.InRange(enterLeft.NormalizedPosition, 0.24, 0.26);
    }

    [Fact]
    public void TryHandleLocalCursorMove_IgnoresDisconnectedPeers()
    {
        var sm = new RoutingStateMachine(
        [
            new PeerLinkConfig(ClientRight, ScreenEdge.Right),
            new PeerLinkConfig(ClientLeft, ScreenEdge.Left),
        ]);

        sm.OnPeerConnected(ClientLeft);

        // ClientRight は未接続なので右端に触れても遷移しない
        Assert.False(sm.TryHandleLocalCursorMove(new PointInt(1919, 540), HostMonitors, out var msg));
        Assert.Null(msg);
        Assert.Equal(RoutingState.LocalActive, sm.State);
    }

    [Fact]
    public void OnPeerDisconnected_HandlesActiveAndInactivePeersCorrectly()
    {
        var sm = new RoutingStateMachine(
        [
            new PeerLinkConfig(ClientRight, ScreenEdge.Right),
            new PeerLinkConfig(ClientLeft, ScreenEdge.Left),
        ]);

        sm.OnPeerConnected(ClientRight);
        sm.OnPeerConnected(ClientLeft);
        Assert.True(sm.TryHandleLocalCursorMove(new PointInt(1919, 540), HostMonitors, out _));

        // 非アクティブな ClientLeft が切断されても、ClientRight のフォーカスは維持され抑止解除は不要
        Assert.False(sm.OnPeerDisconnected(ClientLeft));
        Assert.Equal(RoutingState.RemoteActive, sm.State);
        Assert.Equal(ClientRight, sm.ActiveRemotePeerId);

        // 再接続してからアクティブな ClientRight を切断 -> 他ピアが残るので LocalActive へ戻り抑止解除必須
        sm.OnPeerConnected(ClientLeft);
        Assert.True(sm.OnPeerDisconnected(ClientRight));
        Assert.Equal(RoutingState.LocalActive, sm.State);
        Assert.Null(sm.ActiveRemotePeerId);

        // 最後のピア ClientLeft を LocalActive 状態で切断 -> Disconnected になる（抑止解除は不要）
        Assert.False(sm.OnPeerDisconnected(ClientLeft));
        Assert.Equal(RoutingState.Disconnected, sm.State);
    }

    [Fact]
    public void OnPeerDisconnected_SoleActivePeer_ReturnsTrueAndMovesToDisconnected()
    {
        var sm = new RoutingStateMachine(new PeerLinkConfig(ClientRight, ScreenEdge.Right));
        sm.OnPeerConnected(ClientRight);
        Assert.True(sm.TryHandleLocalCursorMove(new PointInt(1919, 540), HostMonitors, out _));

        var mustRelease = sm.OnPeerDisconnected(ClientRight);

        Assert.True(mustRelease);
        Assert.Equal(RoutingState.Disconnected, sm.State);
        Assert.Null(sm.ActiveRemotePeerId);
    }

    [Fact]
    public void TriggerEmergencyReturn_ForcesLocalActiveAndReturnsPreviousPeerId()
    {
        var sm = new RoutingStateMachine(new PeerLinkConfig(ClientRight, ScreenEdge.Right));
        sm.OnPeerConnected(ClientRight);
        Assert.True(sm.TryHandleLocalCursorMove(new PointInt(1919, 540), HostMonitors, out _));

        var previousPeer = sm.TriggerEmergencyReturn();

        Assert.Equal(ClientRight, previousPeer);
        Assert.Equal(RoutingState.LocalActive, sm.State);
        Assert.Null(sm.ActiveRemotePeerId);
    }

    [Fact]
    public void Constructor_RejectsDuplicatePeerOrDuplicateEdge()
    {
        Assert.Throws<ArgumentException>(() => new RoutingStateMachine(
        [
            new PeerLinkConfig(ClientRight, ScreenEdge.Right),
            new PeerLinkConfig(ClientRight, ScreenEdge.Left),
        ]));

        Assert.Throws<ArgumentException>(() => new RoutingStateMachine(
        [
            new PeerLinkConfig(ClientRight, ScreenEdge.Right),
            new PeerLinkConfig(ClientLeft, ScreenEdge.Right),
        ]));
    }
}
