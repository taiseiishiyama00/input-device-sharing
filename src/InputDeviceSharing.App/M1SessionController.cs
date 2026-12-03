using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using InputDeviceSharing.Core.Routing;
using InputDeviceSharing.Platform.Windows.Display;
using InputDeviceSharing.Platform.Windows.Input;
using InputDeviceSharing.Protocol;
using InputDeviceSharing.Transport;

namespace InputDeviceSharing.App;

/// <summary>
/// M1 検証用の薄いセッション結合コントローラ。
/// 状態遷移・通信・フックのロジックはすべて Core / Transport / Platform.Windows に委譲する。
/// </summary>
public sealed class M1SessionController : IAsyncDisposable
{
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private CancellationTokenSource? _sessionCts;
    private ITransportServer? _server;
    private ITransportSession? _session;
    private Win32InputHook? _inputHook;
    private HostSessionRouter? _hostRouter;
    private ClientSessionRouter? _clientRouter;

    public bool IsRunning => _sessionCts is not null;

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

    public async Task StartHostAsync(
        string remoteHost,
        int port,
        string preSharedKey,
        ScreenEdge exitEdge,
        CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);

            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _sessionCts = cts;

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
            var link = new PeerLinkConfig(session.RemotePeerId, exitEdge);
            var router = new HostSessionRouter(hook, topology, session, link);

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
            _hostRouter = router;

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
        CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);

            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _sessionCts = cts;

            var localPeerId = new PeerId($"client-{Environment.MachineName}");
            var server = new SecureTcpServer(IPAddress.Any, port, preSharedKey, localPeerId);
            _server = server;

            NotifyStatus($"待機中（ポート {server.BoundPort} / ローカル IP: {GetLocalIPv4Summary()}）...");

            var session = await server.AcceptSessionAsync(cts.Token).ConfigureAwait(false);
            var injector = new Win32InputInjector();
            var topology = new Win32DisplayTopologyProvider();
            var router = new ClientSessionRouter(injector, topology, session);

            router.FocusActiveChanged += active =>
            {
                NotifyStatus(active
                    ? $"操作受信中（親 PC: {session.RemotePeerId}）"
                    : $"接続中・待機（親 PC: {session.RemotePeerId}）");
            };

            session.Disconnected += reason => NotifyStatus($"切断: {reason}");

            _session = session;
            _clientRouter = router;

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

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _lifecycleLock.Dispose();
    }

    private async Task StopCoreAsync()
    {
        var cts = _sessionCts;
        _sessionCts = null;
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
}
