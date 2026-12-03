using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using InputDeviceSharing.Platform.Windows.Audio;
using InputDeviceSharing.Platform.Windows.Display;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.App;

public partial class MainWindow : Window
{
    private readonly M1SessionController _controller;
    private readonly DispatcherTimer _diagnosticsTimer;
    private IReadOnlyList<AudioDeviceInfo> _currentAudioDevices = [];

    public MainWindow()
    {
        InitializeComponent();

        _controller = ((App)Application.Current).SessionController;
        _controller.StatusChanged += OnControllerStatusChanged;

        LocalIpTextBox.Text = M1SessionController.GetLocalIPv4Summary();
        MonitorSummaryTextBlock.Text = $"モニター: {M1SessionController.GetMonitorSummary()}";
        DiagnosticsTextBlock.Text = _controller.GetDiagnosticsSnapshot();

        RefreshAudioDeviceList();

        _diagnosticsTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(200),
        };
        _diagnosticsTimer.Tick += (_, _) => DiagnosticsTextBlock.Text = _controller.GetDiagnosticsSnapshot();
        _diagnosticsTimer.Start();

        UpdateInputFieldStates(isRunning: false);
    }

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        RefreshAudioDeviceList();
        UpdateInputFieldStates(isRunning: _controller.IsRunning);
    }

    private void OnClipboardSyncCheckChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        _controller.ClipboardSyncEnabled = ClipboardSyncCheckBox.IsChecked == true;
    }

    private void OnAudioCheckChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        UpdateInputFieldStates(isRunning: _controller.IsRunning);
    }

    private void OnRefreshAudioDevicesClicked(object sender, RoutedEventArgs e)
    {
        RefreshAudioDeviceList();
    }

    private void OnAudioModeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        _controller.AudioRoutingMode = GetSelectedAudioRoutingMode();
    }

    private async void OnStartClicked(object sender, RoutedEventArgs e)
    {
        string psk = PskPasswordBox.Password;
        if (string.IsNullOrWhiteSpace(psk))
        {
            MessageBox.Show(this, "事前共有鍵 (PSK) を入力してください。", "入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!int.TryParse(PortTextBox.Text.Trim(), out int port) || port is < 1 or > 65535)
        {
            MessageBox.Show(this, "ポート番号は 1〜65535 の整数で入力してください。", "入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        bool isHost = HostModeRadio.IsChecked == true;
        string remoteHost = RemoteIpTextBox.Text.Trim();
        if (isHost && string.IsNullOrWhiteSpace(remoteHost))
        {
            MessageBox.Show(this, "接続先 IP アドレスを入力してください。", "入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ScreenEdge exitEdge = GetSelectedEdge();
        SoftwareCursorMode cursorMode = GetSelectedSoftwareCursorMode();
        bool enableClipboard = ClipboardSyncCheckBox.IsChecked == true;
        bool enableAudio = AudioSharingCheckBox.IsChecked == true;
        string? selectedAudioDeviceId = GetSelectedAudioDeviceId();
        AudioRoutingMode audioMode = GetSelectedAudioRoutingMode();

        UpdateInputFieldStates(isRunning: true);

        try
        {
            if (isHost)
            {
                await _controller.StartHostAsync(
                    remoteHost,
                    port,
                    psk,
                    exitEdge,
                    enableClipboard,
                    enableAudio,
                    selectedAudioDeviceId,
                    audioMode);
            }
            else
            {
                await _controller.StartClientAsync(
                    port,
                    psk,
                    cursorMode,
                    enableClipboard,
                    enableAudio,
                    selectedAudioDeviceId);
            }
        }
        catch (OperationCanceledException)
        {
            StatusTextBlock.Text = "停止中";
            UpdateInputFieldStates(isRunning: false);
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"エラー: {ex.Message}";
            UpdateInputFieldStates(isRunning: false);
        }
    }

    private async void OnStopClicked(object sender, RoutedEventArgs e)
    {
        StopButton.IsEnabled = false;
        try
        {
            await _controller.StopAsync();
        }
        finally
        {
            UpdateInputFieldStates(isRunning: false);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _diagnosticsTimer.Stop();
        _controller.StatusChanged -= OnControllerStatusChanged;
        _controller.EmergencyStopSync();
        base.OnClosing(e);
    }

    private void OnControllerStatusChanged(string status)
    {
        _ = Dispatcher.InvokeAsync(() => StatusTextBlock.Text = status);
    }

    private void RefreshAudioDeviceList()
    {
        bool isHost = HostModeRadio.IsChecked == true;
        AudioDeviceLabel.Text = isHost ? "送信マイク (親 PC)" : "仮想マイク出力先 (子 PC)";

        _currentAudioDevices = isHost
            ? M1SessionController.GetCaptureDevices()
            : M1SessionController.GetRenderDevices();

        AudioDeviceComboBox.Items.Clear();

        if (_currentAudioDevices.Count == 0)
        {
            AudioDeviceComboBox.Items.Add(new ComboBoxItem { Content = "（利用可能なデバイスなし）", Tag = string.Empty });
            AudioDeviceComboBox.SelectedIndex = 0;
            AudioHintTextBlock.Text = isHost
                ? "マイクが検出されませんでした（接続後も入力共有は利用できます）。"
                : "再生デバイスが検出されませんでした（子 PC では VB-Cable 等の導入を推奨）。";
            return;
        }

        int preferredIndex = 0;
        for (int i = 0; i < _currentAudioDevices.Count; i++)
        {
            var dev = _currentAudioDevices[i];
            string suffix = dev.IsLikelyVirtualCable
                ? " [仮想ケーブル推奨]"
                : dev.IsDefault
                    ? " [既定]"
                    : string.Empty;

            AudioDeviceComboBox.Items.Add(new ComboBoxItem
            {
                Content = dev.FriendlyName + suffix,
                Tag = dev.DeviceId,
            });

            if (!isHost && dev.IsLikelyVirtualCable)
            {
                preferredIndex = i;
            }
            else if (isHost && dev.IsDefault)
            {
                preferredIndex = i;
            }
        }

        AudioDeviceComboBox.SelectedIndex = preferredIndex;

        if (!isHost)
        {
            bool hasVirtualCable = _currentAudioDevices.Any(d => d.IsLikelyVirtualCable);
            AudioHintTextBlock.Text = hasVirtualCable
                ? "VB-Cable 等の仮想ケーブルを自動選択しました。音声入力アプリの入力デバイスに「CABLE Output」を指定してください。"
                : "VB-Cable (CABLE Input) が見つかりません。子 PC でマイクとして使うには VB-Cable を導入し、出力先に選択してください。";
        }
        else
        {
            AudioHintTextBlock.Text = "マイク出力先（追従／親固定／子固定）は接続中もリアルタイムに切り替えられます。";
        }
    }

    private string? GetSelectedAudioDeviceId()
    {
        if (AudioDeviceComboBox.SelectedItem is ComboBoxItem { Tag: string id } && !string.IsNullOrWhiteSpace(id))
        {
            return id;
        }

        return null;
    }

    private ScreenEdge GetSelectedEdge()
    {
        if (EdgeComboBox.SelectedItem is ComboBoxItem { Tag: string tag } &&
            Enum.TryParse<ScreenEdge>(tag, out var parsed))
        {
            return parsed;
        }

        return ScreenEdge.Right;
    }

    private SoftwareCursorMode GetSelectedSoftwareCursorMode()
    {
        if (SoftwareCursorComboBox.SelectedItem is ComboBoxItem { Tag: string tag } &&
            Enum.TryParse<SoftwareCursorMode>(tag, out var parsed))
        {
            return parsed;
        }

        return SoftwareCursorMode.Auto;
    }

    private AudioRoutingMode GetSelectedAudioRoutingMode()
    {
        if (AudioModeComboBox.SelectedItem is ComboBoxItem { Tag: string tag } &&
            Enum.TryParse<AudioRoutingMode>(tag, out var parsed))
        {
            return parsed;
        }

        return AudioRoutingMode.FollowCursor;
    }

    private void UpdateInputFieldStates(bool isRunning)
    {
        bool isHost = HostModeRadio.IsChecked == true;
        bool audioEnabled = AudioSharingCheckBox.IsChecked == true;

        HostModeRadio.IsEnabled = !isRunning;
        ClientModeRadio.IsEnabled = !isRunning;
        RemoteIpTextBox.IsEnabled = !isRunning && isHost;
        EdgeComboBox.IsEnabled = !isRunning && isHost;
        SoftwareCursorComboBox.IsEnabled = !isRunning && !isHost;
        PortTextBox.IsEnabled = !isRunning;
        PskPasswordBox.IsEnabled = !isRunning;

        AudioSharingCheckBox.IsEnabled = !isRunning;
        AudioDeviceComboBox.IsEnabled = !isRunning && audioEnabled;
        RefreshAudioButton.IsEnabled = !isRunning;
        // マイクピン留めモードは Host 接続中もライブ切替可能
        AudioModeComboBox.IsEnabled = isHost && audioEnabled;

        StartButton.IsEnabled = !isRunning;
        StopButton.IsEnabled = isRunning;
    }
}
