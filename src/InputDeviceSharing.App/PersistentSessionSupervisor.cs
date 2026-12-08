using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using InputDeviceSharing.Core.Audio;
using InputDeviceSharing.Core.Clipboard;
using InputDeviceSharing.Core.Routing;
using InputDeviceSharing.Core.Session;
using InputDeviceSharing.Core.Settings;
using InputDeviceSharing.Platform.Windows.Audio;
using InputDeviceSharing.Platform.Windows.Clipboard;
using InputDeviceSharing.Platform.Windows.Display;
using InputDeviceSharing.Platform.Windows.Input;
using InputDeviceSharing.Platform.Windows.System;
using InputDeviceSharing.Protocol;
using InputDeviceSharing.Transport;

namespace InputDeviceSharing.App;

public enum SupervisorState
{
    Disabled = 0,
    MissingPsk = 1,
    Listening = 2,
    Connecting = 3,
    ConnectedLocal = 4,
    ConnectedRemote = 5,
    Reconnecting = 6,
}

/// <summary>
/// 共有 ON/OFF の状態遷移に基づき、常時 Listen・自動再接続・スリープ復帰復旧を統括する永続スーパーバイザー。
/// ルーティング・暗号化・音声・クリップボードの実処理はすべて Core / Transport / Platform.Windows に委譲する。
/// </summary>
public sealed class PersistentSessionSupervisor : IAsyncDisposable
{
    private readonly SemaphoreSlim _configLock = new(1, 1);
    private readonly SystemPowerAndNetworkMonitor _powerMonitor;
    private readonly ReconnectPolicy _reconnectPolicy = new();

    private AppSettings _settings = new();
    private string _plaintextPsk = string.Empty;

    private CancellationTokenSource? _loopCts;
    private CancellationTokenSource? _attemptCts;
    private Task? _loopTask;

    // アクティブセッション参照（ライブ切替・緊急停止・診断用）
    private volatile Win32InputHook? _activeInputHook;
    private volatile Win32InputInjector? _activeInputInjector;
    private volatile SoftwareCursorOverlay? _activeSoftwareCursor;
    private volatile ClipboardSyncService? _activeClipboardSync;
    private volatile HostAudioSender? _activeHostAudio;
    private volatile WasapiAudioCaptureSource? _activeHostAudioSource;
    private volatile ClientAudioReceiver? _activeClientAudio;
    private volatile WasapiAudioOutputSink? _activeClientAudioSink;
    private volatile SecureUdpMediaTransport? _activeMediaTransport;
    private volatile HostSessionRouter? _activeHostRouter;
    private volatile ClientSessionRouter? _activeClientRouter;

    private long _lastCursorPacked;
    private int _hasLastCursor;
    private int _disposed;

    private SupervisorState _state = SupervisorState.Disabled;
    private string _statusMessage = "共有 OFF（停止中）";
    private string _audioNote = string.Empty;

    public PersistentSessionSupervisor()
    {
        _powerMonitor = new SystemPowerAndNetworkMonitor();
        _powerMonitor.SystemSuspending += OnSystemSuspending;
        _powerMonitor.WakeOrNetworkRecovered += OnWakeOrNetworkRecovered;
    }

    public SupervisorState CurrentState => _state;

    public string StatusMessage => _statusMessage;

    public AppSettings CurrentSettings => _settings;

    public event Action<SupervisorState, string>? StateChanged;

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
                $"#{i + 1}{(m.IsPrimary ? "*" : "")} {m.Width}×{m.Height} [{m.Left},{m.Top}]");
            return $"{monitors.Count} 台 ({string.Join(" / ", parts)})";
        }
        catch (Exception ex)
        {
            return $"取得エラー: {ex.Message}";
        }
    }

    public static IReadOnlyList<AudioDeviceInfo> GetCaptureDevices()
        => WasapiAudioDeviceEnumerator.GetCaptureDevices();

    public static IReadOnlyList<AudioDeviceInfo> GetRenderDevices()
        => WasapiAudioDeviceEnumerator.GetRenderDevices();

    public string GetDiagnosticsSnapshot()
    {
        string clipText = _activeClipboardSync is { } sync
            ? $"クリップボード 送信:{sync.SentCount} 受信:{sync.ReceivedCount} ({sync.LastActivitySummary})"
            : "クリップボード: 待機中";

        string audioText;
        if (_activeHostAudio is { } hostAudio)
        {
            var source = _activeHostAudioSource;
            string captureState = source is { IsCapturing: false }
                ? "マイク復旧中"
                : hostAudio.IsStreaming ? "送信中" : "無音待機";
            long recoveries = source?.RecoveryCount ?? 0;
            string recoverySuffix = recoveries > 0 ? $" 復旧:{recoveries}" : string.Empty;
            audioText = $"マイク送信: [{hostAudio.Mode} / {captureState}] 取込:{hostAudio.CapturedFramesCount}f 送信:{hostAudio.SentFramesCount}f{recoverySuffix}";
        }
        else if (_activeClientAudio is { } clientAudio)
        {
            var sink = _activeClientAudioSink;
            long dropped = _activeMediaTransport?.DroppedInvalidPacketCount ?? 0;
            long recoveries = sink?.RecoveryCount ?? 0;
            string sinkState = sink is { IsPlaying: false }
                ? "出力復旧中"
                : clientAudio.IsGateActive ? "音声出力中" : "無音維持";
            string extraSuffix = (clientAudio.ResyncCount > 0 ? $" 再同期:{clientAudio.ResyncCount}" : string.Empty)
                + (recoveries > 0 ? $" 復旧:{recoveries}" : string.Empty);
            audioText = $"仮想マイク: [{sinkState}] 受信:{clientAudio.ReceivedFramesCount}f 補間:{clientAudio.ConcealedFramesCount} 破棄:{dropped}{extraSuffix}";
        }
        else if (!string.IsNullOrEmpty(_audioNote))
        {
            audioText = $"マイク: {_audioNote}";
        }
        else
        {
            audioText = "マイク: 待機中";
        }

        if (_activeHostRouter is { } host)
        {
            return $"[Host] {host.CurrentState} / 移動転送:{host.ForwardedEventCount} | {clipText} | {audioText}";
        }

        if (_activeClientRouter is { } client)
        {
            string cursorText = Volatile.Read(ref _hasLastCursor) != 0
                ? FormatPackedPoint(Interlocked.Read(ref _lastCursorPacked))
                : "-";
            long moves = _activeInputInjector?.InjectedMouseMoveCount ?? 0;
            long failed = _activeInputInjector?.FailedSendInputCount ?? 0;
            bool softOn = _activeSoftwareCursor?.IsActiveForCurrentEnvironment ?? false;
            return $"[Client] 受信:{(client.IsReceivingFocus ? "操作中" : "待機")} 座標:{cursorText} 注入:{moves}(失敗:{failed}) 描画:{(softOn ? "ON" : "OFF")} | {clipText} | {audioText}";
        }

        bool isRdp = SoftwareCursorOverlay.IsRemoteSession();
        return $"{clipText} | {audioText} | RDP:{(isRdp ? "はい" : "いいえ")}";
    }

    public async Task ApplySettingsAsync(AppSettings settings, string plaintextPsk)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _configLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopLoopLockedAsync().ConfigureAwait(false);

            _settings = settings;
            _plaintextPsk = plaintextPsk ?? string.Empty;
            _audioNote = string.Empty;
            _reconnectPolicy.Reset();

            if (!settings.SharingEnabled)
            {
                SetState(SupervisorState.Disabled, "共有 OFF（停止中）");
                return;
            }

            if (string.IsNullOrWhiteSpace(_plaintextPsk))
            {
                SetState(SupervisorState.MissingPsk, "事前共有鍵 (PSK) を入力して保存すると自動で接続／待機を開始します");
                return;
            }

            var loopCts = new CancellationTokenSource();
            _loopCts = loopCts;
            _loopTask = Task.Run(() => RunSupervisorLoopAsync(settings, _plaintextPsk, loopCts.Token));
        }
        finally
        {
            _configLock.Release();
        }
    }

    public void UpdateClipboardEnabledLive(bool enabled)
    {
        _settings = _settings with { ClipboardSyncEnabled = enabled };
        if (_activeClipboardSync is { } sync)
        {
            sync.IsEnabled = enabled;
        }
    }

    public void UpdateAudioRoutingModeLive(AudioRoutingMode mode)
    {
        _settings = _settings with { AudioRoutingMode = mode };
        _activeHostAudio?.SetMode(mode);
    }

    public void EmergencyReturnLocalSync()
    {
        try
        {
            _activeInputHook?.SetSuppressLocalInput(false);
        }
        catch
        {
        }

        try
        {
            _activeSoftwareCursor?.Hide();
        }
        catch
        {
        }
    }

    public void EmergencyStopSync()
    {
        EmergencyReturnLocalSync();

        try
        {
            _activeInputHook?.Stop();
        }
        catch
        {
        }

        CancelTokenSilently(_attemptCts);
        CancelTokenSilently(_loopCts);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _powerMonitor.SystemSuspending -= OnSystemSuspending;
        _powerMonitor.WakeOrNetworkRecovered -= OnWakeOrNetworkRecovered;
        _powerMonitor.Dispose();

        await _configLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopLoopLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _configLock.Release();
            _configLock.Dispose();
        }
    }

    private void OnSystemSuspending()
    {
        // スリープ直前にローカル抑止を確実に解放し、復帰時にロックアウトしないようにする
        EmergencyReturnLocalSync();
    }

    private void OnWakeOrNetworkRecovered(string reason)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_settings.SharingEnabled)
        {
            return;
        }

        // 進行中の死んだソケット／バックオフ待機を即時中断して即再接続・再待機へ移る
        _reconnectPolicy.Reset();
        CancelTokenSilently(Volatile.Read(ref _attemptCts));
    }

    private async Task StopLoopLockedAsync()
    {
        CancelTokenSilently(_attemptCts);
        CancelTokenSilently(_loopCts);

        var loopTask = _loopTask;
        _loopTask = null;
        if (loopTask is not null)
        {
            try
            {
                await loopTask.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        _attemptCts?.Dispose();
        _attemptCts = null;
        _loopCts?.Dispose();
        _loopCts = null;
    }

    private async Task RunSupervisorLoopAsync(AppSettings settings, string psk, CancellationToken loopCt)
    {
        while (!loopCt.IsCancellationRequested)
        {
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(loopCt);
            Volatile.Write(ref _attemptCts, attemptCts);

            try
            {
                if (settings.Role == AppRole.Host)
                {
                    await RunHostAttemptAsync(settings, psk, attemptCts.Token).ConfigureAwait(false);
                }
                else
                {
                    await RunClientListenLoopAsync(settings, psk, attemptCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (loopCt.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // スリープ復帰やネットワーク復旧トリガーによる即時リスタート
                continue;
            }
            catch (Exception ex)
            {
                if (loopCt.IsCancellationRequested)
                {
                    break;
                }

                TimeSpan delay = _reconnectPolicy.NextDelay();
                SetState(
                    SupervisorState.Reconnecting,
                    $"再試行待機中（{delay.TotalSeconds:0}秒後）: {ex.Message}");

                await WaitInterruptibleDelayAsync(delay, loopCt).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.CompareExchange(ref _attemptCts, null, attemptCts);
            }
        }
    }

    private async Task RunHostAttemptAsync(AppSettings settings, string psk, CancellationToken attemptCt)
    {
        SetState(SupervisorState.Connecting, $"子 PC ({settings.RemoteHost}:{settings.Port}) へ接続中...");

        var tcpClient = new SecureTcpClient();
        var localPeerId = new PeerId($"host-{Environment.MachineName}");

        await using var session = await tcpClient.ConnectAsync(
            settings.RemoteHost,
            settings.Port,
            psk,
            localPeerId,
            attemptCt).ConfigureAwait(false);

        _reconnectPolicy.Reset();

        using var hook = new Win32InputHook();
        var topology = new Win32DisplayTopologyProvider();
        using var clipboardProvider = new Win32ClipboardProvider();
        await using var clipboardSync = new ClipboardSyncService(clipboardProvider, session)
        {
            IsEnabled = _settings.ClipboardSyncEnabled,
        };

        SecureUdpMediaTransport? mediaTransport = null;
        WasapiAudioCaptureSource? audioSource = null;
        HostAudioSender? hostAudio = null;

        try
        {
            if (settings.AudioSharingEnabled && session is SecureTcpSession secureSession)
            {
                (mediaTransport, audioSource, hostAudio) = await TryStartHostAudioAsync(
                    settings,
                    secureSession,
                    attemptCt).ConfigureAwait(false);
            }

            var disconnectedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Disconnected += reason => disconnectedTcs.TrySetResult(reason);

            var link = new PeerLinkConfig(session.RemotePeerId, settings.ExitEdge);
            await using var router = new HostSessionRouter(
                hook,
                topology,
                session,
                link,
                additionalMessageHandler: clipboardSync.HandleIncomingMessageAsync,
                emitAudioGateMessages: hostAudio is null);

            router.StateChanged += (routingState, peer) =>
            {
                hostAudio?.SetRoutingState(routingState, peer);

                switch (routingState)
                {
                    case RoutingState.LocalActive:
                        SetState(SupervisorState.ConnectedLocal, $"接続中・ローカル操作中（相手: {session.RemotePeerId}）");
                        break;
                    case RoutingState.RemoteActive:
                        SetState(SupervisorState.ConnectedRemote, $"リモート操作中 → {peer}（緊急復帰: Ctrl+Alt+Home）");
                        break;
                    default:
                        disconnectedTcs.TrySetResult("ルーティング切断");
                        break;
                }
            };

            _activeInputHook = hook;
            _activeClipboardSync = clipboardSync;
            _activeMediaTransport = mediaTransport;
            _activeHostAudioSource = audioSource;
            _activeHostAudio = hostAudio;
            _activeHostRouter = router;

            clipboardSync.Start();
            await router.StartAsync(attemptCt).ConfigureAwait(false);
            hostAudio?.SetRoutingState(router.CurrentState, router.ActiveRemotePeerId);

            SetState(SupervisorState.ConnectedLocal, $"接続中・ローカル操作中（相手: {session.RemotePeerId} / 境界: {settings.ExitEdge}）");

            using var reg = attemptCt.Register(() => disconnectedTcs.TrySetCanceled(attemptCt));
            string disconnectReason = await disconnectedTcs.Task.ConfigureAwait(false);

            if (!attemptCt.IsCancellationRequested)
            {
                throw new IOException($"切断されました ({disconnectReason})");
            }
        }
        finally
        {
            _activeHostRouter = null;
            _activeHostAudio = null;
            _activeHostAudioSource = null;
            _activeMediaTransport = null;
            _activeClipboardSync = null;
            _activeInputHook = null;

            try
            {
                hook.SetSuppressLocalInput(false);
            }
            catch
            {
            }

            if (hostAudio is not null)
            {
                await hostAudio.DisposeAsync().ConfigureAwait(false);
            }

            if (mediaTransport is not null)
            {
                await mediaTransport.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task RunClientListenLoopAsync(AppSettings settings, string psk, CancellationToken attemptCt)
    {
        var localPeerId = new PeerId($"client-{Environment.MachineName}");
        await using var server = new SecureTcpServer(IPAddress.Any, settings.Port, psk, localPeerId);
        _reconnectPolicy.Reset();

        // 共有 ON の間は切断後も即座に次の接続待機へ戻る永続 Listen ループ
        while (!attemptCt.IsCancellationRequested)
        {
            SetState(
                SupervisorState.Listening,
                $"接続待機中（ポート {server.BoundPort} / IP: {GetLocalIPv4Summary()}）");

            ITransportSession session;
            try
            {
                session = await server.AcceptSessionAsync(attemptCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // PSK 不一致や不正クライアント接続時は Listen を落とさず待機継続
                SetState(SupervisorState.Listening, $"接続拒否 ({ex.Message}) — 待機継続中");
                await Task.Delay(300, attemptCt).ConfigureAwait(false);
                continue;
            }

            await using (session)
            {
                await HandleAcceptedClientSessionAsync(settings, session, attemptCt).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleAcceptedClientSessionAsync(
        AppSettings settings,
        ITransportSession session,
        CancellationToken attemptCt)
    {
        var injector = new Win32InputInjector();
        var topology = new Win32DisplayTopologyProvider();
        SoftwareCursorMode cursorMode = ParseCursorMode(settings.SoftwareCursorMode);
        using var overlay = new SoftwareCursorOverlay(cursorMode);
        using var clipboardProvider = new Win32ClipboardProvider();
        await using var clipboardSync = new ClipboardSyncService(clipboardProvider, session)
        {
            IsEnabled = _settings.ClipboardSyncEnabled,
        };

        SecureUdpMediaTransport? mediaTransport = null;
        WasapiAudioOutputSink? audioSink = null;
        ClientAudioReceiver? clientAudio = null;

        try
        {
            if (settings.AudioSharingEnabled && session is SecureTcpSession secureSession)
            {
                (mediaTransport, audioSink, clientAudio) = await TryStartClientAudioAsync(
                    settings,
                    secureSession,
                    attemptCt).ConfigureAwait(false);
            }

            var disconnectedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Disconnected += reason =>
            {
                overlay.Hide();
                clientAudio?.HandleAudioGate(false);
                disconnectedTcs.TrySetResult(reason);
            };

            await using var router = new ClientSessionRouter(
                injector,
                topology,
                session,
                additionalMessageHandler: async (message, ct) =>
                {
                    if (message is AudioGateMessage)
                    {
                        if (clientAudio is not null)
                        {
                            await clientAudio.HandleControlMessageAsync(message, ct).ConfigureAwait(false);
                        }

                        return;
                    }

                    await clipboardSync.HandleIncomingMessageAsync(message, ct).ConfigureAwait(false);
                });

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

                SetState(
                    active ? SupervisorState.ConnectedRemote : SupervisorState.ConnectedLocal,
                    active
                        ? $"操作受信中（親 PC: {session.RemotePeerId}）"
                        : $"接続中・待機（親 PC: {session.RemotePeerId}）");
            };

            _activeInputInjector = injector;
            _activeSoftwareCursor = overlay;
            _activeClipboardSync = clipboardSync;
            _activeMediaTransport = mediaTransport;
            _activeClientAudioSink = audioSink;
            _activeClientAudio = clientAudio;
            _activeClientRouter = router;

            clipboardSync.Start();
            await router.StartAsync(attemptCt).ConfigureAwait(false);
            SetState(SupervisorState.ConnectedLocal, $"接続完了・待機（親 PC: {session.RemotePeerId}）");

            using var reg = attemptCt.Register(() => disconnectedTcs.TrySetCanceled(attemptCt));
            await disconnectedTcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _activeClientRouter = null;
            _activeClientAudio = null;
            _activeClientAudioSink = null;
            _activeMediaTransport = null;
            _activeClipboardSync = null;
            _activeSoftwareCursor = null;
            _activeInputInjector = null;
            Volatile.Write(ref _hasLastCursor, 0);

            overlay.Hide();

            if (clientAudio is not null)
            {
                await clientAudio.DisposeAsync().ConfigureAwait(false);
            }

            if (mediaTransport is not null)
            {
                await mediaTransport.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<(SecureUdpMediaTransport?, WasapiAudioCaptureSource?, HostAudioSender?)> TryStartHostAudioAsync(
        AppSettings settings,
        SecureTcpSession secureSession,
        CancellationToken ct)
    {
        const int maxAttempts = 3;
        Exception? lastException = null;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            SecureUdpMediaTransport? mediaTransport = null;
            WasapiAudioCaptureSource? audioSource = null;
            HostAudioSender? hostAudio = null;

            try
            {
                IPAddress? targetIp = secureSession.RemoteAddress;
                if (targetIp is null && IPAddress.TryParse(settings.RemoteHost, out var parsedIp))
                {
                    targetIp = parsedIp;
                }

                if (targetIp is null)
                {
                    _audioNote = "宛先 IP 解決不可";
                    return (null, null, null);
                }

                byte[] udpKey = new byte[AesGcmMediaPacketCipher.KeySize];
                try
                {
                    secureSession.CopyUdpMediaKey(udpKey);
                    mediaTransport = new SecureUdpMediaTransport(
                        IPAddress.Any,
                        bindPort: 0,
                        sessionId: secureSession.SessionId,
                        udpMediaKey: udpKey,
                        remoteEndPoint: new IPEndPoint(targetIp, settings.Port));
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(udpKey);
                }

                audioSource = new WasapiAudioCaptureSource(secureSession.SessionId);
                var codec = new PcmS16LeCodec();
                hostAudio = new HostAudioSender(
                    audioSource,
                    mediaTransport,
                    secureSession,
                    codec,
                    secureSession.RemotePeerId,
                    secureSession.SessionId);
                hostAudio.SetMode(_settings.AudioRoutingMode);
                await hostAudio.StartAsync(settings.CaptureDeviceId, ct).ConfigureAwait(false);
                _audioNote = string.Empty;
                return (mediaTransport, audioSource, hostAudio);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await DisposeHostAudioAttemptAsync(hostAudio, audioSource, mediaTransport).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                lastException = ex;
                await DisposeHostAudioAttemptAsync(hostAudio, audioSource, mediaTransport).ConfigureAwait(false);

                // スリープ復帰直後やデバイス切替直後の一時的な初期化失敗を吸収する
                if (attempt < maxAttempts)
                {
                    await Task.Delay(250 * attempt, ct).ConfigureAwait(false);
                }
            }
        }

        _audioNote = $"マイク起動スキップ ({lastException?.Message})";
        return (null, null, null);
    }

    private async Task<(SecureUdpMediaTransport?, WasapiAudioOutputSink?, ClientAudioReceiver?)> TryStartClientAudioAsync(
        AppSettings settings,
        SecureTcpSession secureSession,
        CancellationToken ct)
    {
        const int maxAttempts = 3;
        Exception? lastException = null;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            string? renderDeviceId = ResolveClientRenderDeviceId(settings.RenderDeviceId);
            if (string.IsNullOrWhiteSpace(renderDeviceId))
            {
                if (attempt < maxAttempts)
                {
                    await Task.Delay(250 * attempt, ct).ConfigureAwait(false);
                    continue;
                }

                _audioNote = "VB-Cable 未検出（仮想マイク待機スキップ）";
                return (null, null, null);
            }

            SecureUdpMediaTransport? mediaTransport = null;
            WasapiAudioOutputSink? audioSink = null;
            ClientAudioReceiver? clientAudio = null;

            try
            {
                byte[] udpKey = new byte[AesGcmMediaPacketCipher.KeySize];
                try
                {
                    secureSession.CopyUdpMediaKey(udpKey);
                    mediaTransport = new SecureUdpMediaTransport(
                        IPAddress.Any,
                        bindPort: settings.Port,
                        sessionId: secureSession.SessionId,
                        udpMediaKey: udpKey);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(udpKey);
                }

                audioSink = new WasapiAudioOutputSink();
                var codec = new PcmS16LeCodec();
                clientAudio = new ClientAudioReceiver(mediaTransport, audioSink, codec);
                await clientAudio.StartAsync(renderDeviceId, ct).ConfigureAwait(false);
                _audioNote = string.Empty;
                return (mediaTransport, audioSink, clientAudio);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await DisposeClientAudioAttemptAsync(clientAudio, audioSink, mediaTransport).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                lastException = ex;
                await DisposeClientAudioAttemptAsync(clientAudio, audioSink, mediaTransport).ConfigureAwait(false);

                // 再接続直後の UDP ポート解放待ちやオーディオエンドポイント準備遅延を吸収する
                if (attempt < maxAttempts)
                {
                    await Task.Delay(250 * attempt, ct).ConfigureAwait(false);
                }
            }
        }

        _audioNote = $"出力スキップ ({lastException?.Message})";
        return (null, null, null);
    }

    private static async Task DisposeHostAudioAttemptAsync(
        HostAudioSender? hostAudio,
        WasapiAudioCaptureSource? audioSource,
        SecureUdpMediaTransport? mediaTransport)
    {
        if (hostAudio is not null)
        {
            await hostAudio.DisposeAsync().ConfigureAwait(false);
        }
        else if (audioSource is not null)
        {
            await audioSource.DisposeAsync().ConfigureAwait(false);
        }

        if (mediaTransport is not null)
        {
            await mediaTransport.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task DisposeClientAudioAttemptAsync(
        ClientAudioReceiver? clientAudio,
        WasapiAudioOutputSink? audioSink,
        SecureUdpMediaTransport? mediaTransport)
    {
        if (clientAudio is not null)
        {
            await clientAudio.DisposeAsync().ConfigureAwait(false);
        }
        else if (audioSink is not null)
        {
            await audioSink.DisposeAsync().ConfigureAwait(false);
        }

        if (mediaTransport is not null)
        {
            await mediaTransport.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static string? ResolveClientRenderDeviceId(string? configuredDeviceId)
    {
        var devices = WasapiAudioDeviceEnumerator.GetRenderDevices();
        if (!string.IsNullOrWhiteSpace(configuredDeviceId))
        {
            var matched = devices.FirstOrDefault(d => string.Equals(d.DeviceId, configuredDeviceId, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                return matched.DeviceId;
            }
        }

        // 自動モード: 真の VB-Cable (CABLE Input) を最優先で自動選択。未導入時は誤ってスピーカーへ流さない。
        var vbCable = devices.FirstOrDefault(d => WasapiAudioDeviceEnumerator.IsVbCableDeviceName(d.FriendlyName));
        return vbCable?.DeviceId;
    }

    private async Task WaitInterruptibleDelayAsync(TimeSpan delay, CancellationToken loopCt)
    {
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(loopCt);
        Volatile.Write(ref _attemptCts, waitCts);
        try
        {
            await Task.Delay(delay, waitCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!loopCt.IsCancellationRequested)
        {
            // スリープ復帰やネットワーク復旧による即時解除
        }
        finally
        {
            Interlocked.CompareExchange(ref _attemptCts, null, waitCts);
        }
    }

    private void SetState(SupervisorState state, string message)
    {
        _state = state;
        _statusMessage = message;
        StateChanged?.Invoke(state, message);
    }

    private static SoftwareCursorMode ParseCursorMode(string value)
        => Enum.TryParse<SoftwareCursorMode>(value, ignoreCase: true, out var parsed)
            ? parsed
            : SoftwareCursorMode.Auto;

    private static void CancelTokenSilently(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static long PackPoint(int x, int y) => ((long)x << 32) | (uint)y;

    private static string FormatPackedPoint(long packed)
        => $"({(int)(packed >> 32)}, {unchecked((int)packed)})";
}
