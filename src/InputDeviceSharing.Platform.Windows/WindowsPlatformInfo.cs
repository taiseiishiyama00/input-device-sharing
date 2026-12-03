using System.Runtime.Versioning;

[assembly: SupportedOSPlatform("windows")]

namespace InputDeviceSharing.Platform.Windows;

/// <summary>
/// Windows プラットフォームアダプタのアセンブリ情報および機能メタデータ。
/// </summary>
public static class WindowsPlatformInfo
{
    public const string PlatformName = "Windows";
}
