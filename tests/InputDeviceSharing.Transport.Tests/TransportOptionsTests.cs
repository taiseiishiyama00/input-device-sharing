using InputDeviceSharing.Transport;

namespace InputDeviceSharing.Transport.Tests;

public sealed class TransportOptionsTests
{
    [Fact]
    public void DefaultOptions_AreValid()
    {
        var options = new TransportOptions();
        options.Validate();

        Assert.Equal(24850, options.Port);
        Assert.Equal(TimeSpan.FromSeconds(1), options.HeartbeatInterval);
        Assert.Equal(TimeSpan.FromSeconds(3), options.HeartbeatTimeout);
    }

    [Fact]
    public void Validate_ThrowsWhenTimeoutNotGreaterThanInterval()
    {
        var options = new TransportOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(3),
            HeartbeatTimeout = TimeSpan.FromSeconds(3),
        };

        Assert.Throws<ArgumentOutOfRangeException>(() => options.Validate());
    }
}
