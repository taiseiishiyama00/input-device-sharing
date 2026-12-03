using InputDeviceSharing.Core.Abstractions;

namespace InputDeviceSharing.Core.Tests;

public sealed class MonitorRectTests
{
    [Fact]
    public void WidthAndHeight_AreCalculatedFromBounds()
    {
        var monitor = new MonitorRect(Left: -1920, Top: 0, Right: 0, Bottom: 1080, IsPrimary: false);

        Assert.Equal(1920, monitor.Width);
        Assert.Equal(1080, monitor.Height);
    }
}
