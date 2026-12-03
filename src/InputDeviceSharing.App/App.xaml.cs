using System.Windows;
using System.Windows.Threading;
using InputDeviceSharing.Core.Settings;
using InputDeviceSharing.Platform.Windows.Security;
using InputDeviceSharing.Platform.Windows.System;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.App;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\InputDeviceSharing_SingleInstance_Mutex";
    private const string ShowWindowEventName = @"Local\InputDeviceSharing_ShowWindow_Event";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private CancellationTokenSource? _activationWatchCts;

    private TrayIconHost? _trayHost;
    private MainWindow? _mainWindow;
    private bool _isExplicitExiting;

    public AppSettingsStore SettingsStore { get; } = new(
        AppSettingsStore.DefaultSettingsFilePath,
        new DpapiSecretProtector());

    public PersistentSessionSupervisor Supervisor { get; } = new();

    public AppSettings CurrentSettings { get; private set; } = new();

    public string CurrentPlaintextPsk { get; private set; } = string.Empty;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            // 既に常駐中のインスタンスへ設定画面表示を通知して終了
            try
            {
                using var existingEvent = EventWaitHandle.OpenExisting(ShowWindowEventName);
                existingEvent.Set();
            }
            catch
            {
            }

            Shutdown(0);
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        StartActivationWatcher();

        (CurrentSettings, CurrentPlaintextPsk) = SettingsStore.Load();

        // レジストリ実態と設定の自動起動フラグを同期
        bool actualStartup = WindowsStartupManager.IsEnabled();
        if (CurrentSettings.StartWithWindows != actualStartup)
        {
            CurrentSettings = CurrentSettings with { StartWithWindows = actualStartup };
        }

        _trayHost = new TrayIconHost();
        _trayHost.OpenSettingsRequested += () => Dispatcher.Invoke(ShowSettingsWindow);
        _trayHost.SharingToggled += enabled => _ = Dispatcher.InvokeAsync(() => ToggleSharingAsync(enabled));
        _trayHost.AudioModeChanged += mode => _ = Dispatcher.InvokeAsync(() => ChangeAudioModeAsync(mode));
        _trayHost.EmergencyReturnRequested += () => Supervisor.EmergencyReturnLocalSync();
        _trayHost.ExitRequested += () => _ = Dispatcher.InvokeAsync(ExitApplicationAsync);

        Supervisor.StateChanged += OnSupervisorStateChanged;

        _mainWindow = new MainWindow(this);

        bool startMinimized = e.Args.Any(arg =>
            string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(arg, "--autostart", StringComparison.OrdinalIgnoreCase));

        if (!startMinimized)
        {
            ShowSettingsWindow();
        }

        UpdateTrayState();

        // 保存済み設定で自動的に Listen / 接続を開始
        _ = Supervisor.ApplySettingsAsync(CurrentSettings, CurrentPlaintextPsk);
    }

    public async Task SaveAndApplySettingsAsync(AppSettings newSettings, string plaintextPsk)
    {
        try
        {
            WindowsStartupManager.SetEnabled(newSettings.StartWithWindows);
        }
        catch
        {
            // 自動起動レジストリ変更失敗時も設定保存・共有開始自体は継続
        }

        CurrentSettings = SettingsStore.Save(newSettings, plaintextPsk);
        CurrentPlaintextPsk = plaintextPsk;

        UpdateTrayState();
        _mainWindow?.SyncFromAppState();

        await Supervisor.ApplySettingsAsync(CurrentSettings, CurrentPlaintextPsk).ConfigureAwait(false);
    }

    public async Task ToggleSharingAsync(bool enabled)
    {
        var updated = CurrentSettings with { SharingEnabled = enabled };
        await SaveAndApplySettingsAsync(updated, CurrentPlaintextPsk);
    }

    public async Task ChangeAudioModeAsync(AudioRoutingMode mode)
    {
        CurrentSettings = SettingsStore.Save(CurrentSettings with { AudioRoutingMode = mode }, CurrentPlaintextPsk);
        Supervisor.UpdateAudioRoutingModeLive(mode);
        UpdateTrayState();
        _mainWindow?.SyncFromAppState();
        await Task.CompletedTask;
    }

    public void UpdateClipboardLiveAndSave(bool enabled)
    {
        CurrentSettings = SettingsStore.Save(CurrentSettings with { ClipboardSyncEnabled = enabled }, CurrentPlaintextPsk);
        Supervisor.UpdateClipboardEnabledLive(enabled);
    }

    public void ShowSettingsWindow()
    {
        if (_mainWindow is null)
        {
            return;
        }

        _mainWindow.SyncFromAppState();
        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }

        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();
        _mainWindow.Topmost = true;
        _mainWindow.Topmost = false;
        _mainWindow.Focus();
    }

    public bool IsExplicitExiting => _isExplicitExiting;

    public void NotifyMinimizedToTray()
    {
        _trayHost?.ShowTrayHintBalloon(
            "Input Device Sharing",
            "タスクトレイで常駐を続けています。アイコンをクリックすると設定画面を開けます。");
    }

    public async Task ExitApplicationAsync()
    {
        if (_isExplicitExiting)
        {
            return;
        }

        _isExplicitExiting = true;
        Supervisor.EmergencyStopSync();

        try
        {
            await Supervisor.DisposeAsync();
        }
        catch
        {
        }

        _trayHost?.Dispose();
        _trayHost = null;

        _activationWatchCts?.Cancel();
        _showWindowEvent?.Dispose();
        _singleInstanceMutex?.Dispose();

        _mainWindow?.Close();
        Shutdown(0);
    }

    private void OnSupervisorStateChanged(SupervisorState state, string message)
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            UpdateTrayState();
            _mainWindow?.OnSupervisorStateUpdated(state, message);
        });
    }

    private void UpdateTrayState()
    {
        _trayHost?.UpdateState(
            Supervisor.CurrentState,
            Supervisor.StatusMessage,
            CurrentSettings.SharingEnabled,
            CurrentSettings.Role == AppRole.Host,
            CurrentSettings.AudioRoutingMode);
    }

    private void StartActivationWatcher()
    {
        _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
        _activationWatchCts = new CancellationTokenSource();
        var ct = _activationWatchCts.Token;

        _ = Task.Run(() =>
        {
            WaitHandle[] handles = [_showWindowEvent, ct.WaitHandle];
            while (!ct.IsCancellationRequested)
            {
                int signaled = WaitHandle.WaitAny(handles);
                if (signaled == 0)
                {
                    _ = Dispatcher.InvokeAsync(ShowSettingsWindow);
                }
                else
                {
                    break;
                }
            }
        });
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        Supervisor.EmergencyStopSync();
        _trayHost?.Dispose();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Supervisor.EmergencyStopSync();
    }
}
