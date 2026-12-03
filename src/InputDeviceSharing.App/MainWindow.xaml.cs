using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using InputDeviceSharing.Core.Settings;
using InputDeviceSharing.Platform.Windows.Audio;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.App;

public partial class MainWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const string VbCableDownloadUrl = "https://vb-audio.com/Cable/";

    private readonly App _app;
    private readonly DispatcherTimer _diagnosticsTimer;
    private bool _isSyncingUi;
    private bool _hasShownMinimizeHint;

    public MainWindow(App app)
    {
        InitializeComponent();
        _app = app;

        LocalIpTextBox.Text = PersistentSessionSupervisor.GetLocalIPv4Summary();
        MonitorSummaryText.Text = $"モニター: {PersistentSessionSupervisor.GetMonitorSummary()}";

        SyncFromAppState();
        OnSupervisorStateUpdated(_app.Supervisor.CurrentState, _app.Supervisor.StatusMessage);

        _diagnosticsTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(250),
        };
        _diagnosticsTimer.Tick += (_, _) =>
        {
            if (IsVisible)
            {
                DiagnosticsText.Text = _app.Supervisor.GetDiagnosticsSnapshot();
            }
        };
        _diagnosticsTimer.Start();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // Windows 11/10 のネイティブタイトルバーをダークモードに統一する
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            int useDarkMode = 1;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDarkMode, sizeof(int));
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_app.IsExplicitExiting)
        {
            // × ボタンは終了せずタスクトレイへ格納して常駐を維持する
            e.Cancel = true;
            Hide();
            if (!_hasShownMinimizeHint)
            {
                _hasShownMinimizeHint = true;
                _app.NotifyMinimizedToTray();
            }

            return;
        }

        _diagnosticsTimer.Stop();
        base.OnClosing(e);
    }

    public void SyncFromAppState()
    {
        _isSyncingUi = true;
        try
        {
            AppSettings s = _app.CurrentSettings;

            SharingToggleSwitch.IsChecked = s.SharingEnabled;
            SharingToggleLabel.Text = s.SharingEnabled ? "共有 ON" : "共有 OFF";

            HostModeRadio.IsChecked = s.Role == AppRole.Host;
            ClientModeRadio.IsChecked = s.Role == AppRole.Client;

            RemoteIpTextBox.Text = s.RemoteHost;
            PortTextBox.Text = s.Port.ToString();
            PskPasswordBox.Password = _app.CurrentPlaintextPsk;

            EdgeLeftRadio.IsChecked = s.ExitEdge == ScreenEdge.Left;
            EdgeRightRadio.IsChecked = s.ExitEdge == ScreenEdge.Right;
            EdgeTopRadio.IsChecked = s.ExitEdge == ScreenEdge.Top;
            EdgeBottomRadio.IsChecked = s.ExitEdge == ScreenEdge.Bottom;

            SelectComboByTag(SoftwareCursorComboBox, s.SoftwareCursorMode);

            ClipboardSyncCheckBox.IsChecked = s.ClipboardSyncEnabled;
            AudioSharingCheckBox.IsChecked = s.AudioSharingEnabled;

            PinFollowRadio.IsChecked = s.AudioRoutingMode == AudioRoutingMode.FollowCursor;
            PinHostRadio.IsChecked = s.AudioRoutingMode == AudioRoutingMode.PinToHost;
            PinClientRadio.IsChecked = s.AudioRoutingMode == AudioRoutingMode.PinToClient;

            AutoStartCheckBox.IsChecked = s.StartWithWindows;

            RefreshAudioDevices(s.CaptureDeviceId, s.RenderDeviceId);
            ApplyRoleVisibility();
            DiagnosticsText.Text = _app.Supervisor.GetDiagnosticsSnapshot();
        }
        finally
        {
            _isSyncingUi = false;
        }
    }

    public void OnSupervisorStateUpdated(SupervisorState state, string message)
    {
        StatusDetailText.Text = message;
        HeaderSubtitleText.Text = message;

        (string pillText, string dotColorHex, string pillBgHex) = state switch
        {
            SupervisorState.ConnectedLocal => ("接続中", "#22C55E", "#123023"),
            SupervisorState.ConnectedRemote => ("リモート操作中", "#38BDF8", "#102A3D"),
            SupervisorState.Listening => ("待機中 (Listen)", "#F59E0B", "#312412"),
            SupervisorState.Connecting => ("接続試行中", "#F59E0B", "#312412"),
            SupervisorState.Reconnecting => ("自動再接続中", "#F59E0B", "#312412"),
            SupervisorState.MissingPsk => ("PSK 未設定", "#F97316", "#351F14"),
            _ => ("停止中", "#94A3B8", "#1E293B"),
        };

        StatusPillText.Text = pillText;
        StatusDot.Fill = (SolidColorBrush)new BrushConverter().ConvertFromString(dotColorHex)!;
        StatusPillBorder.Background = (SolidColorBrush)new BrushConverter().ConvertFromString(pillBgHex)!;
    }

    private void OnRoleChanged(object sender, RoutedEventArgs e)
    {
        if (_isSyncingUi || !IsLoaded)
        {
            return;
        }

        ApplyRoleVisibility();
    }

    private async void OnSharingToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_isSyncingUi || !IsLoaded)
        {
            return;
        }

        bool enabled = SharingToggleSwitch.IsChecked == true;
        SharingToggleLabel.Text = enabled ? "共有 ON" : "共有 OFF";
        await SaveCurrentUiSettingsAsync(showFeedback: true);
    }

    private void OnClipboardToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_isSyncingUi || !IsLoaded)
        {
            return;
        }

        _app.UpdateClipboardLiveAndSave(ClipboardSyncCheckBox.IsChecked == true);
        ShowSaveFeedback("クリップボード設定を反映しました");
    }

    private void OnAudioToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_isSyncingUi || !IsLoaded)
        {
            return;
        }

        ApplyRoleVisibility();
    }

    private async void OnAudioPinChanged(object sender, RoutedEventArgs e)
    {
        if (_isSyncingUi || !IsLoaded)
        {
            return;
        }

        await _app.ChangeAudioModeAsync(GetSelectedAudioMode());
        ShowSaveFeedback("マイク出力先（ピン留め）を即時切替しました");
    }

    private void OnRefreshAudioDevicesClicked(object sender, RoutedEventArgs e)
    {
        RefreshAudioDevices(GetSelectedTag(HostMicComboBox), GetSelectedTag(ClientRenderComboBox));
    }

    private void OnCopyLocalIpClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            string primaryIp = LocalIpTextBox.Text.Split(',')[0].Trim();
            if (!string.IsNullOrEmpty(primaryIp))
            {
                Clipboard.SetText(primaryIp);
                ShowSaveFeedback($"IP アドレス ({primaryIp}) をコピーしました");
            }
        }
        catch
        {
        }
    }

    private void OnOpenVbCableSiteClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(VbCableDownloadUrl) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private void OnMinimizeToTrayClicked(object sender, RoutedEventArgs e)
    {
        Hide();
        if (!_hasShownMinimizeHint)
        {
            _hasShownMinimizeHint = true;
            _app.NotifyMinimizedToTray();
        }
    }

    private async void OnSaveAndApplyClicked(object sender, RoutedEventArgs e)
    {
        await SaveCurrentUiSettingsAsync(showFeedback: true);
    }

    private async Task SaveCurrentUiSettingsAsync(bool showFeedback)
    {
        if (!int.TryParse(PortTextBox.Text.Trim(), out int port) || port is < 1 or > 65535)
        {
            MessageBox.Show(this, "ポート番号は 1〜65535 の整数で入力してください。", "入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        AppRole role = HostModeRadio.IsChecked == true ? AppRole.Host : AppRole.Client;
        string remoteHost = RemoteIpTextBox.Text.Trim();
        if (role == AppRole.Host && string.IsNullOrWhiteSpace(remoteHost))
        {
            MessageBox.Show(this, "親 PC モードでは接続先（子 PC）の IP アドレスを入力してください。", "入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string psk = PskPasswordBox.Password;
        var updated = new AppSettings
        {
            Role = role,
            SharingEnabled = SharingToggleSwitch.IsChecked == true,
            RemoteHost = string.IsNullOrWhiteSpace(remoteHost) ? "127.0.0.1" : remoteHost,
            Port = port,
            ExitEdge = GetSelectedEdge(),
            SoftwareCursorMode = GetSelectedTag(SoftwareCursorComboBox) ?? "Auto",
            ClipboardSyncEnabled = ClipboardSyncCheckBox.IsChecked == true,
            AudioSharingEnabled = AudioSharingCheckBox.IsChecked == true,
            CaptureDeviceId = GetSelectedTag(HostMicComboBox),
            RenderDeviceId = GetSelectedTag(ClientRenderComboBox),
            AudioRoutingMode = GetSelectedAudioMode(),
            StartWithWindows = AutoStartCheckBox.IsChecked == true,
        };

        SaveApplyButton.IsEnabled = false;
        try
        {
            await _app.SaveAndApplySettingsAsync(updated, psk);
            if (showFeedback)
            {
                ShowSaveFeedback("設定を保存・反映しました（次回起動時も自動復元されます）");
            }
        }
        finally
        {
            SaveApplyButton.IsEnabled = true;
        }
    }

    private void RefreshAudioDevices(string? savedCaptureId, string? savedRenderId)
    {
        // 1. Host 向け物理マイク一覧
        var captures = PersistentSessionSupervisor.GetCaptureDevices();
        HostMicComboBox.Items.Clear();
        HostMicComboBox.Items.Add(new ComboBoxItem { Content = "既定のマイク（自動）", Tag = string.Empty });
        int capSelected = 0;

        for (int i = 0; i < captures.Count; i++)
        {
            var d = captures[i];
            HostMicComboBox.Items.Add(new ComboBoxItem
            {
                Content = d.IsDefault ? $"{d.FriendlyName} [既定]" : d.FriendlyName,
                Tag = d.DeviceId,
            });
            if (!string.IsNullOrWhiteSpace(savedCaptureId) &&
                string.Equals(d.DeviceId, savedCaptureId, StringComparison.OrdinalIgnoreCase))
            {
                capSelected = i + 1;
            }
        }

        HostMicComboBox.SelectedIndex = capSelected;

        // 2. Client 向け仮想マイク（VB-Cable 自動検出 ＋ 詳細手動選択）
        var renders = PersistentSessionSupervisor.GetRenderDevices();
        var vbCable = renders.FirstOrDefault(d => WasapiAudioDeviceEnumerator.IsVbCableDeviceName(d.FriendlyName));

        ClientRenderComboBox.Items.Clear();
        ClientRenderComboBox.Items.Add(new ComboBoxItem
        {
            Content = vbCable is not null
                ? $"自動（検出済み: {vbCable.FriendlyName}）"
                : "自動（VB-Cable を検出したら自動接続）",
            Tag = string.Empty,
        });

        int renSelected = 0;
        for (int i = 0; i < renders.Count; i++)
        {
            var d = renders[i];
            string label = WasapiAudioDeviceEnumerator.IsVbCableDeviceName(d.FriendlyName)
                ? $"{d.FriendlyName} [VB-Cable]"
                : d.IsLikelyVirtualCable
                    ? $"{d.FriendlyName} [仮想オーディオ]"
                    : d.FriendlyName;
            ClientRenderComboBox.Items.Add(new ComboBoxItem { Content = label, Tag = d.DeviceId });

            if (!string.IsNullOrWhiteSpace(savedRenderId) &&
                string.Equals(d.DeviceId, savedRenderId, StringComparison.OrdinalIgnoreCase))
            {
                renSelected = i + 1;
            }
        }

        ClientRenderComboBox.SelectedIndex = renSelected;

        // 子 PC 向け仮想マイク状態バナーの明快な案内
        if (vbCable is not null)
        {
            VirtualMicTitleText.Text = "✅ 仮想マイク（VB-Cable）を自動検出済み";
            VirtualMicDescText.Text = "親 PC の音声は自動で VB-Cable へ送られます。子 PC の音声入力／AI アプリのマイク設定で「CABLE Output」を選択してください。";
            OpenVbCableButton.Visibility = Visibility.Collapsed;
        }
        else if (renSelected > 0)
        {
            VirtualMicTitleText.Text = "⚙️ 手動指定した仮想オーディオへ出力中";
            VirtualMicDescText.Text = "詳細設定で選択したデバイスへ音声を流し込みます。";
            OpenVbCableButton.Visibility = Visibility.Visible;
        }
        else
        {
            VirtualMicTitleText.Text = "ℹ️ 仮想マイク（VB-Cable）が見つかりません";
            VirtualMicDescText.Text = "Windows の仕様上、子 PC に新しい仮想マイクを追加するには無料の「VB-Cable」の導入が必要です（導入後は再読込で自動認識されます）。";
            OpenVbCableButton.Visibility = Visibility.Visible;
        }
    }

    private void ApplyRoleVisibility()
    {
        bool isHost = HostModeRadio.IsChecked == true;
        bool audioEnabled = AudioSharingCheckBox.IsChecked == true;

        RemoteIpLabel.Visibility = isHost ? Visibility.Visible : Visibility.Collapsed;
        RemoteIpTextBox.Visibility = isHost ? Visibility.Visible : Visibility.Collapsed;
        HostEdgeRow.Visibility = isHost ? Visibility.Visible : Visibility.Collapsed;
        ClientCursorRow.Visibility = isHost ? Visibility.Collapsed : Visibility.Visible;

        HostAudioPanel.Visibility = isHost && audioEnabled ? Visibility.Visible : Visibility.Collapsed;
        ClientAudioPanel.Visibility = !isHost && audioEnabled ? Visibility.Visible : Visibility.Collapsed;
    }

    private ScreenEdge GetSelectedEdge()
    {
        if (EdgeLeftRadio.IsChecked == true) return ScreenEdge.Left;
        if (EdgeTopRadio.IsChecked == true) return ScreenEdge.Top;
        if (EdgeBottomRadio.IsChecked == true) return ScreenEdge.Bottom;
        return ScreenEdge.Right;
    }

    private AudioRoutingMode GetSelectedAudioMode()
    {
        if (PinHostRadio.IsChecked == true) return AudioRoutingMode.PinToHost;
        if (PinClientRadio.IsChecked == true) return AudioRoutingMode.PinToClient;
        return AudioRoutingMode.FollowCursor;
    }

    private static string? GetSelectedTag(ComboBox combo)
        => combo.SelectedItem is ComboBoxItem { Tag: string tag } && !string.IsNullOrWhiteSpace(tag)
            ? tag
            : null;

    private static void SelectComboByTag(ComboBox combo, string targetTag)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem { Tag: string tag } &&
                string.Equals(tag, targetTag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }

        if (combo.Items.Count > 0)
        {
            combo.SelectedIndex = 0;
        }
    }

    private void ShowSaveFeedback(string text)
    {
        SaveFeedbackText.Text = text;
        SaveFeedbackText.Foreground = (SolidColorBrush)new BrushConverter().ConvertFromString("#38BDF8")!;
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);
}
