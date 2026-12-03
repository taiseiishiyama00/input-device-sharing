using InputDeviceSharing.Core.Session;

namespace InputDeviceSharing.Core.Tests;

public sealed class ReconnectPolicyTests
{
    [Fact]
    public void NextDelay_BacksOffToCapAndResetsCleanly()
    {
        var policy = new ReconnectPolicy();

        Assert.Equal(TimeSpan.FromSeconds(1), policy.NextDelay());
        Assert.Equal(TimeSpan.FromSeconds(2), policy.NextDelay());
        Assert.Equal(TimeSpan.FromSeconds(3), policy.NextDelay());
        Assert.Equal(TimeSpan.FromSeconds(5), policy.NextDelay());
        Assert.Equal(TimeSpan.FromSeconds(5), policy.NextDelay());
        Assert.Equal(5, policy.ConsecutiveFailures);

        policy.Reset();
        Assert.Equal(0, policy.ConsecutiveFailures);
        Assert.Equal(TimeSpan.FromSeconds(1), policy.NextDelay());
    }
}
