using System.Net.NetworkInformation;
using Microsoft.Win32;

namespace InputDeviceSharing.Platform.Windows.System;

/// <summary>
/// Windows のスリープ／休止復帰およびネットワーク復旧イベントを監視し、
/// 永続スーパーバイザーへ即時再接続・再待機トリガーを通知する。
/// </summary>
public sealed class SystemPowerAndNetworkMonitor : IDisposable
{
    private int _disposed;

    public event Action<string>? WakeOrNetworkRecovered;
    public event Action? SystemSuspending;

    public SystemPowerAndNetworkMonitor()
    {
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            SystemSuspending?.Invoke();
        }
        else if (e.Mode == PowerModes.Resume)
        {
            WakeOrNetworkRecovered?.Invoke("スリープ復帰を検知");
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable)
        {
            WakeOrNetworkRecovered?.Invoke("ネットワーク復旧を検知");
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        WakeOrNetworkRecovered?.Invoke("ネットワーク変更を検知");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
    }
}
