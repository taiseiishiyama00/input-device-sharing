using InputDeviceSharing.Platform.Windows.Input;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Platform.Windows.Tests;

public sealed class EmergencyHotkeyDetectorTests
{
    [Theory]
    [InlineData(EmergencyHotkeyDetector.VkControl, EmergencyHotkeyDetector.VkMenu)]
    [InlineData(EmergencyHotkeyDetector.VkLControl, EmergencyHotkeyDetector.VkLMenu)]
    [InlineData(EmergencyHotkeyDetector.VkRControl, EmergencyHotkeyDetector.VkRMenu)]
    [InlineData(EmergencyHotkeyDetector.VkLControl, EmergencyHotkeyDetector.VkRMenu)]
    [InlineData(EmergencyHotkeyDetector.VkRControl, EmergencyHotkeyDetector.VkLMenu)]
    public void CtrlAltHome_AllLeftRightAndGenericVariants_TriggersOnHomeDown(ushort ctrlVk, ushort altVk)
    {
        var detector = new EmergencyHotkeyDetector();

        Assert.False(detector.ProcessKey(ctrlVk, isKeyUp: false));
        Assert.False(detector.ProcessKey(altVk, isKeyUp: false));
        Assert.True(detector.IsCtrlPressed);
        Assert.True(detector.IsAltPressed);

        Assert.True(detector.ProcessKey(EmergencyHotkeyDetector.VkHome, isKeyUp: false));
        Assert.False(detector.ProcessKey(EmergencyHotkeyDetector.VkHome, isKeyUp: true));
    }

    [Fact]
    public void PartialCombos_DoNotTrigger()
    {
        var detector = new EmergencyHotkeyDetector();

        // Home のみ
        Assert.False(detector.ProcessKey(EmergencyHotkeyDetector.VkHome, isKeyUp: false));

        // Ctrl + Home のみ
        Assert.False(detector.ProcessKey(EmergencyHotkeyDetector.VkLControl, isKeyUp: false));
        Assert.False(detector.ProcessKey(EmergencyHotkeyDetector.VkHome, isKeyUp: false));
        Assert.False(detector.ProcessKey(EmergencyHotkeyDetector.VkLControl, isKeyUp: true));

        // Alt + Home のみ
        Assert.False(detector.ProcessKey(EmergencyHotkeyDetector.VkLMenu, isKeyUp: false));
        Assert.False(detector.ProcessKey(EmergencyHotkeyDetector.VkHome, isKeyUp: false));
        Assert.False(detector.ProcessKey(EmergencyHotkeyDetector.VkLMenu, isKeyUp: true));

        // Ctrl + Alt + 別キー
        Assert.False(detector.ProcessKey(EmergencyHotkeyDetector.VkLControl, isKeyUp: false));
        Assert.False(detector.ProcessKey(EmergencyHotkeyDetector.VkLMenu, isKeyUp: false));
        Assert.False(detector.ProcessKey(0x41, isKeyUp: false)); // 'A'
    }

    [Fact]
    public void ReleaseModifier_PreventsTrigger()
    {
        var detector = new EmergencyHotkeyDetector();

        detector.ProcessKey(EmergencyHotkeyDetector.VkLControl, KeyFlags.None);
        detector.ProcessKey(EmergencyHotkeyDetector.VkLMenu, KeyFlags.None);
        detector.ProcessKey(EmergencyHotkeyDetector.VkLMenu, KeyFlags.KeyUp);

        Assert.True(detector.IsCtrlPressed);
        Assert.False(detector.IsAltPressed);
        Assert.False(detector.ProcessKey(EmergencyHotkeyDetector.VkHome, KeyFlags.None));
    }

    [Fact]
    public void ReleasingOneCtrlWhileOtherCtrlHeld_StillTriggers()
    {
        var detector = new EmergencyHotkeyDetector();

        detector.ProcessKey(EmergencyHotkeyDetector.VkLControl, isKeyUp: false);
        detector.ProcessKey(EmergencyHotkeyDetector.VkRControl, isKeyUp: false);
        detector.ProcessKey(EmergencyHotkeyDetector.VkLMenu, isKeyUp: false);
        detector.ProcessKey(EmergencyHotkeyDetector.VkLControl, isKeyUp: true);

        Assert.True(detector.IsCtrlPressed);
        Assert.True(detector.ProcessKey(EmergencyHotkeyDetector.VkHome, isKeyUp: false));
    }

    [Fact]
    public void Reset_ClearsHeldModifiers()
    {
        var detector = new EmergencyHotkeyDetector();

        detector.ProcessKey(EmergencyHotkeyDetector.VkLControl, isKeyUp: false);
        detector.ProcessKey(EmergencyHotkeyDetector.VkLMenu, isKeyUp: false);
        detector.Reset();

        Assert.False(detector.IsCtrlPressed);
        Assert.False(detector.IsAltPressed);
        Assert.False(detector.ProcessKey(EmergencyHotkeyDetector.VkHome, isKeyUp: false));
    }
}
