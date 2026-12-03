using System.Collections.Concurrent;
using System.Net;
using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Core.Routing;
using InputDeviceSharing.Core.Tests.Fakes;
using InputDeviceSharing.Protocol;
using InputDeviceSharing.Transport;

namespace InputDeviceSharing.Core.Tests;

/// <summary>
/// 実 TCP ループバック（PSK-ECDH + AES-256-GCM + Heartbeat）上で
/// HostSessionRouter と ClientSessionRouter を結合したフルスタック E2E テスト。
/// </summary>
public sealed class RealTcpSessionRouterEndToEndTests
{
    private const string TestPsk = "m1-e2e-shared-secret-key-2026";

    private static readonly IReadOnlyList<MonitorRect> HostDualMonitors =
    [
        new MonitorRect(Left: -1920, Top: 0, Right: 0, Bottom: 1080, IsPrimary: false),
        new MonitorRect(Left: 0, Top: 0, Right: 2560, Bottom: 1440, IsPrimary: true),
    ];

    private static readonly IReadOnlyList<MonitorRect> ClientDualMonitors =
    [
        new MonitorRect(Left: 0, Top: 0, Right: 1920, Bottom: 1080, IsPrimary: true),
        new MonitorRect(Left: 1920, Top: 100, Right: 3200, Bottom: 1124, IsPrimary: false),
    ];

    [Fact]
    public async Task FullStackOverRealEncryptedTcp_MultiMonitorRoundtripCooldownAndEmergencyReturn()
    {
        var hostPeer = new PeerId("host-e2e");
        var clientPeer = new PeerId("client-e2e");
        var fakeTime = new ManualTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));

        await using var server = new SecureTcpServer(IPAddress.Loopback, 0, TestPsk, clientPeer);
        var clientConnector = new SecureTcpClient();

        var acceptTask = server.AcceptSessionAsync();
        await using var hostSession = await clientConnector.ConnectAsync("127.0.0.1", server.BoundPort, TestPsk, hostPeer);
        await using var clientSession = await acceptTask;

        using var capture = new FakeInputCapture();
        var injector = new FakeInputInjector();
        var hostTopology = new FakeDisplayTopologyProvider(HostDualMonitors);
        var clientTopology = new FakeDisplayTopologyProvider(ClientDualMonitors);

        await using var hostRouter = new HostSessionRouter(
            capture,
            hostTopology,
            hostSession,
            new PeerLinkConfig(clientPeer, ScreenEdge.Right),
            reentryCooldown: TimeSpan.FromMilliseconds(150),
            timeProvider: fakeTime);
        await using var clientRouter = new ClientSessionRouter(
            injector,
            clientTopology,
            clientSession);

        var reportedRemoteMoves = new ConcurrentQueue<PointInt>();
        clientRouter.RemoteCursorMoved += pos => reportedRemoteMoves.Enqueue(pos);

        await clientRouter.StartAsync();
        await hostRouter.StartAsync();

        // 1. ホスト右端 (2559, 720) へ到達 -> クライアント左端へ進入
        capture.SimulateMouseMove(x: 2559, y: 720, deltaX: 4, deltaY: 0);

        await WaitUntilAsync(() => clientRouter.IsReceivingFocus);
        Assert.Equal(RoutingState.RemoteActive, hostRouter.CurrentState);
        Assert.True(capture.IsSuppressingLocalInput);
        Assert.Equal(new PointInt(1280, 720), capture.LastAnchorPosition);

        // 2. 進入直後にわずかな左微ブレ (-5px) が来ても 12px インセットのおかげで即座に跳ね返らない
        capture.SimulateMouseMove(x: 1280, y: 720, deltaX: -5, deltaY: 0);
        await WaitUntilAsync(() => injector.GetAbsoluteMoves().Count >= 2);
        Assert.True(clientRouter.IsReceivingFocus);
        Assert.Equal(RoutingState.RemoteActive, hostRouter.CurrentState);

        // 3. 50 回の連続相対移動 + クリック + 日本語 IME キー（半角/全角 0xF3, 変換 0x1C）
        for (int i = 0; i < 50; i++)
        {
            capture.SimulateMouseMove(x: 1280, y: 720, deltaX: 10, deltaY: 1);
        }

        capture.SimulateMouseButton(MouseButton.Left, isDown: true);
        capture.SimulateMouseButton(MouseButton.Left, isDown: false);
        capture.SimulateKey(virtualKey: 0xF3, scanCode: 0x29, flags: KeyFlags.None);
        capture.SimulateKey(virtualKey: 0xF3, scanCode: 0x29, flags: KeyFlags.KeyUp);
        capture.SimulateKey(virtualKey: 0x1C, scanCode: 0x79, flags: KeyFlags.None);

        await WaitUntilAsync(() => injector.GetKeys().Count == 3);
        Assert.True(reportedRemoteMoves.Count >= 52);
        Assert.True(hostRouter.ForwardedEventCount >= 51);

        // 4. クライアント左端を大きく越えて戻る -> キー全解放 & ホスト復帰
        capture.SimulateMouseMove(x: 1280, y: 720, deltaX: -600, deltaY: 0);

        await WaitUntilAsync(() => hostRouter.CurrentState == RoutingState.LocalActive);
        Assert.False(capture.IsSuppressingLocalInput);
        Assert.False(clientRouter.IsReceivingFocus);
        Assert.True(injector.ReleaseAllPressedKeysCount >= 1);
        Assert.Equal(2547, hostTopology.GetCursorPosition().X); // 2559 - 12

        // 5. クールダウン期間中 (150ms 未満) は右端に再接触しても即座に再進入しない（ピンポン防止）
        fakeTime.Advance(TimeSpan.FromMilliseconds(50));
        capture.SimulateMouseMove(x: 2559, y: 720, deltaX: 12, deltaY: 0);
        Assert.Equal(RoutingState.LocalActive, hostRouter.CurrentState);
        Assert.False(capture.IsSuppressingLocalInput);

        // 6. クールダウン経過後は再びシームレスにリモートへ進入できる
        fakeTime.Advance(TimeSpan.FromMilliseconds(150));
        capture.SimulateMouseMove(x: 2559, y: 720, deltaX: 12, deltaY: 0);
        await WaitUntilAsync(() => clientRouter.IsReceivingFocus);
        Assert.Equal(RoutingState.RemoteActive, hostRouter.CurrentState);

        // 7. 緊急復帰 (Ctrl+Alt+Home) -> ホスト即座にローカル解放 & クライアント側キー解放
        int prevReleaseCount = injector.ReleaseAllPressedKeysCount;
        capture.SimulateEmergencyReturn();
        Assert.False(capture.IsSuppressingLocalInput);
        Assert.Equal(RoutingState.LocalActive, hostRouter.CurrentState);

        await WaitUntilAsync(() => !clientRouter.IsReceivingFocus && injector.ReleaseAllPressedKeysCount > prevReleaseCount);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("実 TCP E2E テストの条件待機がタイムアウトしました。");
            }

            await Task.Delay(10);
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }
}
