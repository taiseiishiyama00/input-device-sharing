using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Core.Routing;
using InputDeviceSharing.Core.Tests.Fakes;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Core.Tests;

public sealed class SessionRouterIntegrationTests
{
    private static readonly PeerId HostId = new("host-1");
    private static readonly PeerId ClientId = new("client-1");

    private static readonly IReadOnlyList<MonitorRect> FullHdMonitors =
    [
        new MonitorRect(Left: 0, Top: 0, Right: 1920, Bottom: 1080, IsPrimary: true),
    ];

    [Fact]
    public async Task HostToClientAndBack_ForwardsAllInputAndReturnsCursorCleanly()
    {
        await using var transport = new InMemoryTransportSessionPair(HostId, ClientId);
        using var capture = new FakeInputCapture();
        var injector = new FakeInputInjector();
        var hostTopology = new FakeDisplayTopologyProvider(FullHdMonitors);
        var clientTopology = new FakeDisplayTopologyProvider(FullHdMonitors);

        await using var hostRouter = new HostSessionRouter(
            capture,
            hostTopology,
            transport.HostSession,
            new PeerLinkConfig(ClientId, ScreenEdge.Right),
            reentryCooldown: TimeSpan.Zero);
        await using var clientRouter = new ClientSessionRouter(
            injector,
            clientTopology,
            transport.ClientSession);

        var hostStates = new List<(RoutingState State, PeerId? Peer)>();
        hostRouter.StateChanged += (state, peer) => hostStates.Add((state, peer));

        var clientFocusStates = new List<bool>();
        clientRouter.FocusActiveChanged += active => clientFocusStates.Add(active);

        await clientRouter.StartAsync();
        await hostRouter.StartAsync();

        Assert.Equal(RoutingState.LocalActive, hostRouter.CurrentState);
        Assert.True(capture.IsStarted);
        Assert.False(capture.IsSuppressingLocalInput);

        // 1. ホスト右端へ到達 -> RemoteActive へ遷移しローカル抑止開始
        capture.SimulateMouseMove(x: 1919, y: 540, deltaX: 5, deltaY: 0);

        Assert.Equal(RoutingState.RemoteActive, hostRouter.CurrentState);
        Assert.Equal(ClientId, hostRouter.ActiveRemotePeerId);
        Assert.True(capture.IsSuppressingLocalInput);
        Assert.Equal(new PointInt(960, 540), capture.LastAnchorPosition);

        await WaitUntilAsync(() => clientRouter.IsReceivingFocus);
        Assert.Single(injector.GetAbsoluteMoves());
        Assert.Equal(new PointInt(12, 540), injector.GetAbsoluteMoves()[0]);

        // 2. マウス移動・ボタン・ホイール・キー入力を転送
        capture.SimulateMouseMove(x: 960, y: 540, deltaX: 100, deltaY: -40);
        capture.SimulateMouseButton(MouseButton.Left, isDown: true);
        capture.SimulateMouseWheel(deltaX: 0, deltaY: 120);
        capture.SimulateKey(virtualKey: 0x41, scanCode: 0x1E, flags: KeyFlags.None);

        await WaitUntilAsync(() => injector.GetKeys().Count == 1);

        Assert.Equal(new PointInt(112, 500), injector.GetAbsoluteMoves()[^1]);
        Assert.Equal([(MouseButton.Left, true)], injector.GetMouseButtons());
        Assert.Equal([(0, 120)], injector.GetMouseWheels());
        Assert.Equal([(0x41, 0x1E, KeyFlags.None)], injector.GetKeys());

        // 3. クライアント左端を越える移動 -> キー全解放 + FocusReturnMessage 送信 -> ホスト復帰
        capture.SimulateMouseMove(x: 960, y: 540, deltaX: -150, deltaY: 0);

        await WaitUntilAsync(() => hostRouter.CurrentState == RoutingState.LocalActive);

        Assert.False(clientRouter.IsReceivingFocus);
        Assert.True(injector.ReleaseAllPressedKeysCount >= 1);
        Assert.False(capture.IsSuppressingLocalInput);
        Assert.Null(hostRouter.ActiveRemotePeerId);
        Assert.Equal(new PointInt(1907, 500), hostTopology.GetCursorPosition());

        // AudioGate が ON -> OFF の順で送出されていることを確認
        await WaitUntilAsync(() =>
            transport.HostSession.GetSentMessages().OfType<AudioGateMessage>().Count() == 2);
        var audioGates = transport.HostSession.GetSentMessages().OfType<AudioGateMessage>().ToArray();
        Assert.Equal(new AudioGateMessage(ClientId, true), audioGates[0]);
        Assert.Equal(new AudioGateMessage(ClientId, false), audioGates[1]);

        Assert.Equal([true, false], clientFocusStates);
        Assert.Contains((RoutingState.RemoteActive, ClientId), hostStates);
        Assert.Equal((RoutingState.LocalActive, null), hostStates[^1]);
    }

    [Fact]
    public async Task EmergencyReturn_UnsuppressesSynchronouslyBeforeNetworkSend_AndReleasesClientKeys()
    {
        await using var transport = new InMemoryTransportSessionPair(HostId, ClientId);
        using var capture = new FakeInputCapture();
        var injector = new FakeInputInjector();
        var hostTopology = new FakeDisplayTopologyProvider(FullHdMonitors);
        var clientTopology = new FakeDisplayTopologyProvider(FullHdMonitors);

        await using var hostRouter = new HostSessionRouter(
            capture,
            hostTopology,
            transport.HostSession,
            new PeerLinkConfig(ClientId, ScreenEdge.Right),
            reentryCooldown: TimeSpan.Zero);
        await using var clientRouter = new ClientSessionRouter(
            injector,
            clientTopology,
            transport.ClientSession);

        await clientRouter.StartAsync();
        await hostRouter.StartAsync();

        // リモートフォーカス開始
        capture.SimulateMouseMove(x: 1919, y: 540);
        await WaitUntilAsync(() => clientRouter.IsReceivingFocus);

        // 緊急復帰時の順序検証: SetSuppressLocalInput(false) がネットワーク送信よりも前に同期実行されること
        var eventsOrder = new List<string>();
        capture.OnSuppressChanged = (suppress, _) =>
        {
            if (!suppress)
            {
                eventsOrder.Add("unsuppress");
            }
        };
        transport.HostSession.OnBeforeSend = msg =>
        {
            if (msg is ReleaseAllKeysMessage)
            {
                eventsOrder.Add("send-release");
            }
        };

        capture.SimulateEmergencyReturn();

        // 同期的に即座に抑止解除・LocalActive 復帰していること
        Assert.False(capture.IsSuppressingLocalInput);
        Assert.Equal(RoutingState.LocalActive, hostRouter.CurrentState);
        Assert.Null(hostRouter.ActiveRemotePeerId);

        // クライアント側でも ReleaseAllPressedKeys が呼ばれ、フォーカスが解除されること
        await WaitUntilAsync(() => !clientRouter.IsReceivingFocus && injector.ReleaseAllPressedKeysCount >= 1);
        await WaitUntilAsync(() => eventsOrder.Count >= 2);

        Assert.Equal("unsuppress", eventsOrder[0]);
        Assert.Equal("send-release", eventsOrder[1]);

        // 緊急復帰後もキャプチャは継続しており、再度リモート遷移できること
        Assert.True(capture.IsStarted);
        capture.SimulateMouseMove(x: 1919, y: 200);
        Assert.Equal(RoutingState.RemoteActive, hostRouter.CurrentState);
        Assert.True(capture.IsSuppressingLocalInput);
    }

    [Fact]
    public async Task DisconnectDuringRemoteActive_UnsuppressesHostAndReleasesClientKeys()
    {
        await using var transport = new InMemoryTransportSessionPair(HostId, ClientId);
        using var capture = new FakeInputCapture();
        var injector = new FakeInputInjector();
        var hostTopology = new FakeDisplayTopologyProvider(FullHdMonitors);
        var clientTopology = new FakeDisplayTopologyProvider(FullHdMonitors);

        await using var hostRouter = new HostSessionRouter(
            capture,
            hostTopology,
            transport.HostSession,
            new PeerLinkConfig(ClientId, ScreenEdge.Right),
            reentryCooldown: TimeSpan.Zero);
        await using var clientRouter = new ClientSessionRouter(
            injector,
            clientTopology,
            transport.ClientSession);

        await clientRouter.StartAsync();
        await hostRouter.StartAsync();

        capture.SimulateMouseMove(x: 1919, y: 540);
        await WaitUntilAsync(() => clientRouter.IsReceivingFocus);
        Assert.True(capture.IsSuppressingLocalInput);

        // 通信切断をシミュレート
        transport.SimulateDisconnect("Heartbeat timeout");

        await WaitUntilAsync(() =>
            hostRouter.CurrentState == RoutingState.Disconnected &&
            !clientRouter.IsReceivingFocus &&
            injector.ReleaseAllPressedKeysCount >= 1);

        Assert.False(capture.IsSuppressingLocalInput);
        Assert.Null(hostRouter.ActiveRemotePeerId);
        Assert.False(clientRouter.IsReceivingFocus);
        Assert.True(injector.ReleaseAllPressedKeysCount >= 1);
    }

    [Fact]
    public async Task TransportSendException_TriggersHostFailSafeUnsuppression()
    {
        await using var transport = new InMemoryTransportSessionPair(HostId, ClientId);
        using var capture = new FakeInputCapture();
        var injector = new FakeInputInjector();
        var hostTopology = new FakeDisplayTopologyProvider(FullHdMonitors);
        var clientTopology = new FakeDisplayTopologyProvider(FullHdMonitors);

        await using var hostRouter = new HostSessionRouter(
            capture,
            hostTopology,
            transport.HostSession,
            new PeerLinkConfig(ClientId, ScreenEdge.Right),
            reentryCooldown: TimeSpan.Zero);
        await using var clientRouter = new ClientSessionRouter(
            injector,
            clientTopology,
            transport.ClientSession);

        await clientRouter.StartAsync();
        await hostRouter.StartAsync();

        capture.SimulateMouseMove(x: 1919, y: 540);
        await WaitUntilAsync(() => clientRouter.IsReceivingFocus);
        Assert.True(capture.IsSuppressingLocalInput);

        // 次の入力転送で SendAsync が例外を投げるように仕込む
        transport.HostSession.SendExceptionFactory = msg =>
            msg is MouseMoveRelativeMessage ? new IOException("Simulated socket failure") : null;

        capture.SimulateMouseMove(x: 960, y: 540, deltaX: 15, deltaY: 10);

        await WaitUntilAsync(() =>
            !capture.IsSuppressingLocalInput &&
            hostRouter.CurrentState != RoutingState.RemoteActive);

        Assert.False(capture.IsSuppressingLocalInput);
        Assert.False(capture.IsStarted);
        Assert.Equal(RoutingState.Disconnected, hostRouter.CurrentState);
        Assert.Null(hostRouter.ActiveRemotePeerId);
    }

    [Fact]
    public async Task DisposeDuringRemoteActive_UnsuppressesHostAndReleasesClientKeys()
    {
        await using var transport = new InMemoryTransportSessionPair(HostId, ClientId);
        using var capture = new FakeInputCapture();
        var injector = new FakeInputInjector();
        var hostTopology = new FakeDisplayTopologyProvider(FullHdMonitors);
        var clientTopology = new FakeDisplayTopologyProvider(FullHdMonitors);

        var hostRouter = new HostSessionRouter(
            capture,
            hostTopology,
            transport.HostSession,
            new PeerLinkConfig(ClientId, ScreenEdge.Right));
        var clientRouter = new ClientSessionRouter(
            injector,
            clientTopology,
            transport.ClientSession);

        await clientRouter.StartAsync();
        await hostRouter.StartAsync();

        capture.SimulateMouseMove(x: 1919, y: 540);
        await WaitUntilAsync(() => clientRouter.IsReceivingFocus);
        Assert.True(capture.IsSuppressingLocalInput);

        await hostRouter.DisposeAsync();
        await clientRouter.DisposeAsync();

        Assert.False(capture.IsSuppressingLocalInput);
        Assert.False(capture.IsStarted);
        Assert.False(clientRouter.IsReceivingFocus);
        Assert.True(injector.ReleaseAllPressedKeysCount >= 1);
    }

    [Fact]
    public async Task MultiMonitorUnevenLayout_ClampsClientDeadSpaceAndMapsReturnToHostOuterEdge()
    {
        IReadOnlyList<MonitorRect> hostMonitors =
        [
            new MonitorRect(Left: -1920, Top: 0, Right: 0, Bottom: 1080, IsPrimary: false),
            new MonitorRect(Left: 0, Top: 200, Right: 2560, Bottom: 1640, IsPrimary: true),
        ];

        IReadOnlyList<MonitorRect> clientMonitors =
        [
            new MonitorRect(Left: 0, Top: 0, Right: 1920, Bottom: 1080, IsPrimary: true),
            new MonitorRect(Left: 1920, Top: 200, Right: 3840, Bottom: 1280, IsPrimary: false),
        ];

        await using var transport = new InMemoryTransportSessionPair(HostId, ClientId);
        using var capture = new FakeInputCapture();
        var injector = new FakeInputInjector();
        var hostTopology = new FakeDisplayTopologyProvider(hostMonitors);
        var clientTopology = new FakeDisplayTopologyProvider(clientMonitors);

        await using var hostRouter = new HostSessionRouter(
            capture,
            hostTopology,
            transport.HostSession,
            new PeerLinkConfig(ClientId, ScreenEdge.Right),
            reentryCooldown: TimeSpan.Zero);
        await using var clientRouter = new ClientSessionRouter(
            injector,
            clientTopology,
            transport.ClientSession);

        await clientRouter.StartAsync();
        await hostRouter.StartAsync();

        // 非アクティブ時のクライアント入力は無視される
        await transport.HostSession.SendAsync(new MouseButtonMessage(MouseButton.Left, true));
        await transport.HostSession.SendAsync(new KeyEventMessage(0x41, 0x1E, KeyFlags.None));

        // ホスト右端中央付近 (2559, 920) で離脱 -> クライアント左端中央付近へ進入
        capture.SimulateMouseMove(x: 2559, y: 920);
        await WaitUntilAsync(() => clientRouter.IsReceivingFocus);

        Assert.Empty(injector.GetMouseButtons());
        Assert.Empty(injector.GetKeys());
        Assert.Equal(new PointInt(1280, 920), capture.LastAnchorPosition);
        Assert.Equal(new PointInt(12, 540), injector.GetAbsoluteMoves()[0]);

        // クライアント右モニターの上側デッドスペース (2000, 50) へ向かう移動 -> モニター内にクランプされる
        capture.SimulateMouseMove(x: 1280, y: 920, deltaX: 1988, deltaY: -490);
        await WaitUntilAsync(() => injector.GetAbsoluteMoves().Count >= 2);

        var clampedMove = injector.GetAbsoluteMoves()[^1];
        Assert.True(
            (clampedMove.X >= 0 && clampedMove.X < 1920 && clampedMove.Y >= 0 && clampedMove.Y < 1080) ||
            (clampedMove.X >= 1920 && clampedMove.X < 3840 && clampedMove.Y >= 200 && clampedMove.Y < 1280),
            $"クライアント座標 ({clampedMove.X}, {clampedMove.Y}) がデッドスペース内にあります。");

        // 左方向へ大きく動かしてホストへ復帰
        capture.SimulateMouseMove(x: 1280, y: 920, deltaX: -2500, deltaY: 0);
        await WaitUntilAsync(() => hostRouter.CurrentState == RoutingState.LocalActive);

        var hostReturnPos = hostTopology.GetCursorPosition();
        Assert.Equal(2547, hostReturnPos.X);
        Assert.InRange(hostReturnPos.Y, 200, 1639);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException($"Condition was not met within {timeoutMs}ms.");
            }

            await Task.Delay(10);
        }
    }
}
