using InputDeviceSharing.Platform.Windows.Input;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Platform.Windows.Tests;

public sealed class PressedKeyTrackerTests
{
    [Fact]
    public void Record_TracksPressAndRelease()
    {
        var tracker = new PressedKeyTracker();

        tracker.Record(0x41, 0x1E, KeyFlags.None);
        tracker.Record(Win32KeyMapper.VkLControl, 0x1D, KeyFlags.None);
        Assert.Equal(2, tracker.Count);

        tracker.Record(0x41, 0x1E, KeyFlags.KeyUp);
        Assert.Equal(1, tracker.Count);

        IReadOnlyList<PressedKey> drained = tracker.DrainPressedKeys();
        Assert.Single(drained);
        Assert.Equal(new PressedKey(Win32KeyMapper.VkLControl, 0x1D, IsExtended: false), drained[0]);
        Assert.Equal(0, tracker.Count);
    }

    [Fact]
    public void Record_DeduplicatesRepeatedKeyDownEvents()
    {
        var tracker = new PressedKeyTracker();

        tracker.Record(0x41, 0x1E, KeyFlags.None);
        tracker.Record(0x41, 0x1E, KeyFlags.None);
        tracker.Record(0x41, 0x1E, KeyFlags.None);

        Assert.Equal(1, tracker.Count);

        IReadOnlyList<PressedKey> drained = tracker.DrainPressedKeys();
        Assert.Single(drained);
        Assert.Equal(new PressedKey(0x41, 0x1E, IsExtended: false), drained[0]);
    }

    [Fact]
    public void Record_DistinguishesExtendedAndNonExtendedVariants()
    {
        var tracker = new PressedKeyTracker();

        // Enter (標準) と Numpad Enter (Extended)
        tracker.Record(0x0D, 0x1C, KeyFlags.None);
        tracker.Record(0x0D, 0x1C, KeyFlags.Extended);
        Assert.Equal(2, tracker.Count);

        tracker.Record(0x0D, 0x1C, KeyFlags.KeyUp);
        Assert.Equal(1, tracker.Count);

        IReadOnlyList<PressedKey> drained = tracker.DrainPressedKeys();
        Assert.Single(drained);
        Assert.Equal(new PressedKey(0x0D, 0x1C, IsExtended: true), drained[0]);
    }

    [Fact]
    public void DrainPressedKeys_ReturnsAllHeldKeysAndClearsTracker()
    {
        var tracker = new PressedKeyTracker();

        tracker.Record(Win32KeyMapper.VkLWin, 0x5B, KeyFlags.Extended);
        tracker.Record(0x48, 0x23, KeyFlags.None);
        tracker.Record(Win32KeyMapper.VkRShift, 0x36, KeyFlags.None);

        IReadOnlyList<PressedKey> firstDrain = tracker.DrainPressedKeys();
        Assert.Equal(3, firstDrain.Count);
        Assert.Contains(new PressedKey(Win32KeyMapper.VkLWin, 0x5B, IsExtended: true), firstDrain);
        Assert.Contains(new PressedKey(0x48, 0x23, IsExtended: false), firstDrain);
        Assert.Contains(new PressedKey(Win32KeyMapper.VkRShift, 0x36, IsExtended: false), firstDrain);

        Assert.Equal(0, tracker.Count);
        Assert.Empty(tracker.DrainPressedKeys());
    }
}
