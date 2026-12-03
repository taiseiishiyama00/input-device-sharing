using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using InputDeviceSharing.Platform.Windows.Display;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.App;

public partial class MainWindow : Window
{
    private readonly M1SessionController _controller;
    private readonly DispatcherTimer _diagnosticsTimer;

    public MainWindow()
    {
        InitializeComponent();

        _controller = ((App)Application.Current).SessionController;
        _controller.StatusChanged += OnControllerStatusChanged;

        LocalIpTextBox.Text = M1SessionController.GetLocalIPv4Summary();
        MonitorSummaryTextBlock.Text = $"モニター: {M1SessionController.GetMonitorSummary()}";
        DiagnosticsTextBlock.Text = _controller.GetDiagnosticsSnapshot();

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
        UpdateInputFieldStates(isRunning: true);

        try
        {
            if (isHost)
            {
                await _controller.StartHostAsync(remoteHost, port, psk, exitEdge, enableClipboard);
            }
            else
            {
                await _controller.StartClientAsync(port, psk, cursorMode, enableClipboard);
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

    private void UpdateInputFieldStates(bool isRunning)
    {
        bool isHost = HostModeRadio.IsChecked == true;

        HostModeRadio.IsEnabled = !isRunning;
        ClientModeRadio.IsEnabled = !isRunning;
        RemoteIpTextBox.IsEnabled = !isRunning && isHost;
        EdgeComboBox.IsEnabled = !isRunning && isHost;
        SoftwareCursorComboBox.IsEnabled = !isRunning && !isHost;
        PortTextBox.IsEnabled = !isRunning;
        PskPasswordBox.IsEnabled = !isRunning;

        StartButton.IsEnabled = !isRunning;
        StopButton.IsEnabled = isRunning;
    }
}
