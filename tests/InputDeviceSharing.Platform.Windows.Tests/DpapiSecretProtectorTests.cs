using InputDeviceSharing.Platform.Windows.Audio;
using InputDeviceSharing.Platform.Windows.Security;

namespace InputDeviceSharing.Platform.Windows.Tests;

public sealed class DpapiSecretProtectorTests
{
    [Fact]
    public void ProtectAndUnprotect_RoundtripsUnicodeSecretWithoutExposingPlaintext()
    {
        var protector = new DpapiSecretProtector();
        const string secret = "LAN共有キー-2026!@#";

        string cipher = protector.Protect(secret);

        Assert.False(string.IsNullOrWhiteSpace(cipher));
        Assert.DoesNotContain(secret, cipher);
        Assert.Equal(secret, protector.Unprotect(cipher));
    }

    [Fact]
    public void ProtectAndUnprotect_EmptyString_ReturnsEmpty()
    {
        var protector = new DpapiSecretProtector();

        Assert.Equal(string.Empty, protector.Protect(string.Empty));
        Assert.Equal(string.Empty, protector.Unprotect(string.Empty));
    }

    [Theory]
    [InlineData("CABLE Input (VB-Audio Virtual Cable)", true)]
    [InlineData("VB-Audio Point", true)]
    [InlineData("MOTIV Mix Virtual Input (Shure Virtual Audio)", false)]
    [InlineData("スピーカー (Realtek(R) Audio)", false)]
    public void IsVbCableDeviceName_DistinguishesTrueVbCableFromOtherVirtualDrivers(string name, bool expected)
    {
        Assert.Equal(expected, WasapiAudioDeviceEnumerator.IsVbCableDeviceName(name));
    }
}
