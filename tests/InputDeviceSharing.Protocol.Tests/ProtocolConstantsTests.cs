using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Protocol.Tests;

public sealed class ProtocolConstantsTests
{
    [Fact]
    public void DefaultAudioFrameBytes_Matches48kHz16BitMono10ms()
    {
        Assert.Equal(480, ProtocolConstants.DefaultAudioFrameSamples);
        Assert.Equal(960, ProtocolConstants.DefaultAudioFrameBytes);
    }

    [Fact]
    public void PeerId_ValidatesNonEmptyValue()
    {
        Assert.True(PeerId.Local.IsValid);
        Assert.True(new PeerId("client-01").IsValid);
        Assert.False(new PeerId("   ").IsValid);
    }
}
