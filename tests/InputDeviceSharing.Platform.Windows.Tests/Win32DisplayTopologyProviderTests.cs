using System.Runtime.InteropServices;
using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Platform.Windows.Display;
using InputDeviceSharing.Platform.Windows.Native;

namespace InputDeviceSharing.Platform.Windows.Tests;

public sealed class Win32DisplayTopologyProviderTests
{
    [Fact]
    public void GetMonitors_ReturnsAtLeastOneValidMonitor()
    {
        var provider = new Win32DisplayTopologyProvider();

        IReadOnlyList<MonitorRect> monitors = provider.GetMonitors();

        Assert.NotEmpty(monitors);
        Assert.All(monitors, monitor =>
        {
            Assert.True(monitor.Width > 0, $"Expected positive width, got {monitor.Width}");
            Assert.True(monitor.Height > 0, $"Expected positive height, got {monitor.Height}");
        });
        Assert.Contains(monitors, monitor => monitor.IsPrimary);
    }

    [Fact]
    public void GetCursorPosition_ReturnsPointWithoutThrowing()
    {
        var provider = new Win32DisplayTopologyProvider();

        PointInt pos = provider.GetCursorPosition();

        Assert.True(pos.X > int.MinValue && pos.Y > int.MinValue);
    }

    [Fact]
    public void NativeInputStructSize_MatchesWin32Abi()
    {
        int expectedInputSize = IntPtr.Size == 8 ? 40 : 28;
        Assert.Equal(expectedInputSize, Marshal.SizeOf<NativeMethods.INPUT>());
        Assert.Equal(40, Marshal.SizeOf<NativeMethods.MONITORINFO>());
    }
}
