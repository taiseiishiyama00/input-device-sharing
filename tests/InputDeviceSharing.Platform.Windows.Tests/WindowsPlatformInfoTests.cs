using InputDeviceSharing.Platform.Windows;

namespace InputDeviceSharing.Platform.Windows.Tests;

public sealed class WindowsPlatformInfoTests
{
    [Fact]
    public void PlatformName_IsWindows()
    {
        Assert.Equal("Windows", WindowsPlatformInfo.PlatformName);
    }
}
