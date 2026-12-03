using Microsoft.Win32;

namespace InputDeviceSharing.Platform.Windows.System;

/// <summary>
/// Windows サインイン時の自動起動（HKCU\Software\Microsoft\Windows\CurrentVersion\Run）を管理する。
/// </summary>
public static class WindowsStartupManager
{
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "InputDeviceSharing";

    public static bool IsEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
            return key?.GetValue(ValueName) is string value && !string.IsNullOrWhiteSpace(value);
        }
        catch
        {
            return false;
        }
    }

    public static void SetEnabled(bool enabled, string? executablePath = null)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true)
                               ?? Registry.CurrentUser.CreateSubKey(RunRegistryPath, writable: true);
        if (key is null)
        {
            return;
        }

        if (enabled)
        {
            string exe = !string.IsNullOrWhiteSpace(executablePath)
                ? executablePath
                : Environment.ProcessPath ?? string.Empty;

            if (string.IsNullOrWhiteSpace(exe))
            {
                return;
            }

            key.SetValue(ValueName, $"\"{exe}\" --minimized", RegistryValueKind.String);
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}
