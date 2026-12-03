using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using InputDeviceSharing.Core.Clipboard;
using InputDeviceSharing.Core.Routing;
using InputDeviceSharing.Platform.Windows.Clipboard;
using InputDeviceSharing.Platform.Windows.Display;
using InputDeviceSharing.Platform.Windows.Input;
using InputDeviceSharing.Protocol;
using InputDeviceSharing.Transport;

namespace InputDeviceSharing.App;

/// <summary>
/// M1/M2 検証用の薄いセッション結合コントローラ。
/// 状態遷移・通信・フック・クリップボード同期のロジックはすべて Core / Transport / Platform.Windows に委譲する。
/// </summary>
public sealed class M1SessionController : IAsyncDisposable
{
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private CancellationTokenSource? _sessionCts;
    private ITransportServer? _server;
    private ITransportSession? _session;
    private Win32InputHook? _inputHook;
    private Win32InputInjector? _inputInjector;
    private SoftwareCursorOverlay? _softwareCursor;
    private Win32ClipboardProvider? _clipboardProvider;
    private ClipboardSyncService? _clipboardSync;
    private HostSessionRouter? _hostRouter;
    private ClientSessionRouter? _clientRouter;

    private long _lastCursorPacked;
    private int _hasLastCursor;
    private bool _clipboardSyncEnabled = true;

    public bool IsRunning => Volatile.Read(ref _sessionCts) is not null;

    public bool ClipboardSyncEnabled
    {
        get => Volatile.Read(ref _clipboardSyncEnabled);
        set
        {
            Volatile.Write(ref _clipboardSyncEnabled, value);
            if (_clipboardSync is { } sync)
            {
                sync.IsEnabled = value;
            }
        }
    }

    public event Action<string>? StatusChanged;

    public static string GetLocalIPv4Summary()
    {
        try
        {
            var addresses = NetworkInterface.GetAllNetworkInterfaces()
                .Where(ni => ni.OperationalStatus == OperationalStatus.Up &&
                             ni.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(ni => ni.GetIPProperties().UnicastAddresses)
                .Where(ua => ua.Address.AddressFamily == AddressFamily.InterNetwork &&
                             !IPAddress.IsLoopback(ua.Address))
                .Select(ua => ua.Address.ToString())
                .Distinct()
                .ToArray();

            return addresses.Length > 0 ? string.Join(", ", addresses) : "127.0.0.1";
        }
        catch
        {
            return "取得不可";
        }
    }

    public static string GetMonitorSummary()
    {
        try
        {
            var topology = new Win32DisplayTopologyProvider();
            var monitors = topology.GetMonitors();
            var parts = monitors.Select((m, i) =>
                $"#{i + 1}{(m.IsPrimary ? "*" : "")} [{m.Left},{m.Top}..{m.Right},{m.Bottom}] ({m.Width}x{m.Height})");
            return $"{monitors.Count} 台: {string.Join(" / ", parts)}";
        }
        catch (Exception ex)
        {
            return $"モニター取得エラー: {ex.Message}";
        }
    }

    public string GetDiagnosticsSnapshot()
    {
        string clipText = _clipboardSync is { } sync
            ? $" | クリップボード: 送信 {sync.SentCount} / 受信 {sync.ReceivedCount} ({sync.LastActivitySummary})"
            : string.Empty;

        if (_hostRouter is { } host)
        {
            return $"モード: Host | 状態: {host.CurrentState} | 転送移動数: {host.ForwardedEventCount}{clipText}";
        }

        if (_clientRouter is { } client)
        {
            string cursorText = Volatile.Read(ref _hasLastCursor) != 0
                ? FormatPackedPoint(Interlocked.Read(ref _lastCursorPacked))
                : "-";
            long moves = _inputInjector?.InjectedMouseMoveCount ?? 0;
            long failed = _inputInjector?.FailedSendInputCount ?? 0;
            bool softOn = _softwareCursor?.IsActiveForCurrentEnvironment ?? false;
            return $"モード: Client | 受信中: {(client.IsReceivingFocus ? "はい" : "いいえ")} | 座標: {cursorText} | 注入: {moves} (失敗: {failed}) | 仮想カーソル: {(softOn ? "ON" : "OFF")}{clipText}";
        }

        bool isRdp = SoftwareCursorOverlay.IsRemoteSession();
        return $"待機前 | RDP環境: {(isRdp ? "はい（自動カーソル描画対象）" : "いいえ")}";
    }

    public async Task StartHostAsync(
        string remoteHost,
        int port,
        string preSharedKey,
        ScreenEdge exitEdge,
        bool enableClipboardSync,
        CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);

            Volatile.Write(ref _clipboardSyncEnabled, enableClipboardSync);
            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Volatile.Write(ref _sessionCts, cts);

            NotifyStatus($"接続中 ({remoteHost}:{port})...");

            var client = new SecureTcpClient();
            var localPeerId = new PeerId($"host-{Environment.MachineName}");
            var session = await client.ConnectAsync(
                remoteHost,
                port,
                preSharedKey,
                localPeerId,
                cts.Token).ConfigureAwait(false);

            var hook = new Win32InputHook();
            var topology = new Win32DisplayTopologyProvider();
            var clipboardProvider = new Win32ClipboardProvider();
            var clipboardSync = new ClipboardSyncService(clipboardProvider, session)
            {
                IsEnabled = enableClipboardSync,
            };

            var link = new PeerLinkConfig(session.RemotePeerId, exitEdge);
            var router = new HostSessionRouter(
                hook,
                topology,
                session,
                link,
                additionalMessageHandler: clipboardSync.HandleIncomingMessageAsync);

            router.StateChanged += (state, peer) =>
            {
                string text = state switch
                {
                    RoutingState.LocalActive => $"接続中（ローカル操作中 / 相手: {session.RemotePeerId}）",
                    RoutingState.RemoteActive => $"リモート操作中 → {peer}（緊急復帰: Ctrl+Alt+Home）",
                    _ => "切断されました",
                };
                NotifyStatus(text);
            };

            session.Disconnected += reason => NotifyStatus($"切断: {reason}");

            _session = session;
            _inputHook = hook;
            _clipboardProvider = clipboardProvider;
            _clipboardSync = clipboardSync;
            _hostRouter = router;

            clipboardSync.Start();
            await router.StartAsync(cts.Token).ConfigureAwait(false);
            NotifyStatus($"接続完了（ローカル操作中 / 相手: {session.RemotePeerId} / 境界: {exitEdge}）");
        }
        catch
        {
            await StopCoreAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StartClientAsync(
        int port,
        string preSharedKey,
        SoftwareCursorMode softwareCursorMode,
        bool enableClipboardSync,
        CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);

            Volatile.Write(ref _clipboardSyncEnabled, enableClipboardSync);
            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Volatile.Write(ref _sessionCts, cts);

            var localPeerId = new PeerId($"client-{Environment.MachineName}");
            var server = new SecureTcpServer(IPAddress.Any, port, preSharedKey, localPeerId);
            _server = server;

            NotifyStatus($"待機中（ポート {server.BoundPort} / ローカル IP: {GetLocalIPv4Summary()}）...");

            var session = await server.AcceptSessionAsync(cts.Token).ConfigureAwait(false);
            var injector = new Win32InputInjector();
            var topology = new Win32DisplayTopologyProvider();
            var overlay = new SoftwareCursorOverlay(softwareCursorMode);
            var clipboardProvider = new Win32ClipboardProvider();
            var clipboardSync = new ClipboardSyncService(clipboardProvider, session)
            {
                IsEnabled = enableClipboardSync,
            };

            var router = new ClientSessionRouter(
                injector,
                topology,
                session,
                additionalMessageHandler: clipboardSync.HandleIncomingMessageAsync);

            router.RemoteCursorMoved += pos =>
            {
                Interlocked.Exchange(ref _lastCursorPacked, PackPoint(pos.X, pos.Y));
                Volatile.Write(ref _hasLastCursor, 1);
                overlay.ShowAt(pos.X, pos.Y);
            };

            router.FocusActiveChanged += active =>
            {
                if (!active)
                {
                    overlay.Hide();
                }

                NotifyStatus(active
                    ? $"操作受信中（親 PC: {session.RemotePeerId}）"
                    : $"接続中・待機（親 PC: {session.RemotePeerId}）");
            };

            session.Disconnected += reason =>
            {
                overlay.Hide();
                NotifyStatus($"切断: {reason}");
            };

            _session = session;
            _inputInjector = injector;
            _softwareCursor = overlay;
            _clipboardProvider = clipboardProvider;
            _clipboardSync = clipboardSync;
            _clientRouter = router;

            clipboardSync.Start();
            await router.StartAsync(cts.Token).ConfigureAwait(false);
            NotifyStatus($"接続完了・待機（親 PC: {session.RemotePeerId}）");
        }
        catch
        {
            await StopCoreAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        CancelActiveSession();

        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
            NotifyStatus("停止中");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public void EmergencyStopSync()
    {
        CancelActiveSession();

        try
        {
            _inputHook?.SetSuppressLocalInput(false);
            _inputHook?.Stop();
        }
        catch
        {
        }

        try
        {
            _softwareCursor?.Hide();
        }
        catch
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _lifecycleLock.Dispose();
    }

    private void CancelActiveSession()
    {
        var cts = Volatile.Read(ref _sessionCts);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task StopCoreAsync()
    {
        var cts = Interlocked.Exchange(ref _sessionCts, null);
        if (cts is not null)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (_hostRouter is not null)
        {
            await _hostRouter.DisposeAsync().ConfigureAwait(false);
            _hostRouter = null;
        }

        if (_clientRouter is not null)
        {
            await _clientRouter.DisposeAsync().ConfigureAwait(false);
            _clientRouter = null;
        }

        if (_clipboardSync is not null)
        {
            await _clipboardSync.DisposeAsync().ConfigureAwait(false);
            _clipboardSync = null;
        }

        if (_clipboardProvider is not null)
        {
            _clipboardProvider.Dispose();
            _clipboardProvider = null;
        }

        if (_softwareCursor is not null)
        {
            _softwareCursor.Dispose();
            _softwareCursor = null;
        }

        _inputInjector = null;
        Volatile.Write(ref _hasLastCursor, 0);

        if (_inputHook is not null)
        {
            _inputHook.Dispose();
            _inputHook = null;
        }

        if (_session is not null)
        {
            await _session.DisposeAsync().ConfigureAwait(false);
            _session = null;
        }

        if (_server is not null)
        {
            await _server.DisposeAsync().ConfigureAwait(false);
            _server = null;
        }

        cts?.Dispose();
    }

    private void NotifyStatus(string message) => StatusChanged?.Invoke(message);

    private static long PackPoint(int x, int y) => ((long)x << 32) | (uint)y;

    private static string FormatPackedPoint(long packed)
        => $"({(int)(packed >> 32)}, {unchecked((int)packed)})";
}
