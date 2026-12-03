using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Platform.Windows.Input;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Platform.Windows.Tests;

public sealed class Win32KeyMapperTests
{
    [Fact]
    public void HookAndSendInputFlags_RoundTripExtendedAndKeyUp()
    {
        Assert.Equal(KeyFlags.None, Win32KeyMapper.FromHookFlags(0));
        Assert.Equal(KeyFlags.Extended, Win32KeyMapper.FromHookFlags(Win32KeyMapper.LlkhfExtended));
        Assert.Equal(KeyFlags.KeyUp, Win32KeyMapper.FromHookFlags(Win32KeyMapper.LlkhfUp));
        Assert.Equal(
            KeyFlags.Extended | KeyFlags.KeyUp,
            Win32KeyMapper.FromHookFlags(Win32KeyMapper.LlkhfExtended | Win32KeyMapper.LlkhfUp));
        Assert.Equal(KeyFlags.KeyUp, Win32KeyMapper.FromHookFlags(0, isKeyUpMessage: true));

        Assert.Equal(0u, Win32KeyMapper.ToSendInputFlags(KeyFlags.None));
        Assert.Equal(Win32KeyMapper.KeyEventfExtendedKey, Win32KeyMapper.ToSendInputFlags(KeyFlags.Extended));
        Assert.Equal(Win32KeyMapper.KeyEventfKeyUp, Win32KeyMapper.ToSendInputFlags(KeyFlags.KeyUp));
        Assert.Equal(
            Win32KeyMapper.KeyEventfExtendedKey | Win32KeyMapper.KeyEventfKeyUp,
            Win32KeyMapper.ToSendInputFlags(KeyFlags.Extended | KeyFlags.KeyUp));
    }

    [Theory]
    [InlineData(Win32KeyMapper.VkHankakuZenkakuSbcs, (ushort)0x29)] // 0xF3 半角/全角
    [InlineData(Win32KeyMapper.VkHankakuZenkakuDbcs, (ushort)0x29)] // 0xF4 半角/全角
    [InlineData(Win32KeyMapper.VkConvert, (ushort)0x79)]            // 0x1C 変換
    [InlineData(Win32KeyMapper.VkNonConvert, (ushort)0x7B)]         // 0x1D 無変換
    public void JapaneseImeKeys_PreserveVirtualKeyAndScanCodeWithoutScancodeOnlyFlag(ushort vk, ushort scanCode)
    {
        KeyboardInputEvent downEvent = Win32KeyMapper.FromHook(vk, scanCode, hookFlags: 0, isKeyUpMessage: false);
        Assert.Equal(vk, downEvent.VirtualKey);
        Assert.Equal(scanCode, downEvent.ScanCode);
        Assert.Equal(KeyFlags.None, downEvent.Flags);

        MappedKeyInput mappedDown = Win32KeyMapper.ToSendInput(downEvent.VirtualKey, downEvent.ScanCode, downEvent.Flags);
        Assert.Equal(vk, mappedDown.VirtualKey);
        Assert.Equal(scanCode, mappedDown.ScanCode);
        Assert.Equal(0u, mappedDown.Flags);

        KeyboardInputEvent upEvent = Win32KeyMapper.FromHook(vk, scanCode, Win32KeyMapper.LlkhfUp, isKeyUpMessage: true);
        MappedKeyInput mappedUp = Win32KeyMapper.ToSendInput(upEvent.VirtualKey, upEvent.ScanCode, upEvent.Flags);
        Assert.Equal(vk, mappedUp.VirtualKey);
        Assert.Equal(scanCode, mappedUp.ScanCode);
        Assert.Equal(Win32KeyMapper.KeyEventfKeyUp, mappedUp.Flags);
    }

    [Theory]
    [InlineData(Win32KeyMapper.VkLShift, (ushort)0x2A, 0u, 0u)]
    [InlineData(Win32KeyMapper.VkRShift, (ushort)0x36, 0u, 0u)]
    [InlineData(Win32KeyMapper.VkLControl, (ushort)0x1D, 0u, 0u)]
    [InlineData(Win32KeyMapper.VkRControl, (ushort)0x1D, Win32KeyMapper.LlkhfExtended, Win32KeyMapper.KeyEventfExtendedKey)]
    [InlineData(Win32KeyMapper.VkLMenu, (ushort)0x38, 0u, 0u)]
    [InlineData(Win32KeyMapper.VkRMenu, (ushort)0x38, Win32KeyMapper.LlkhfExtended, Win32KeyMapper.KeyEventfExtendedKey)]
    [InlineData(Win32KeyMapper.VkLWin, (ushort)0x5B, Win32KeyMapper.LlkhfExtended, Win32KeyMapper.KeyEventfExtendedKey)]
    [InlineData(Win32KeyMapper.VkRWin, (ushort)0x5C, Win32KeyMapper.LlkhfExtended, Win32KeyMapper.KeyEventfExtendedKey)]
    public void LeftRightModifiers_PreserveExactVirtualKeyScanCodeAndExtendedFlag(
        ushort vk,
        ushort scanCode,
        uint hookFlags,
        uint expectedSendFlags)
    {
        KeyboardInputEvent captured = Win32KeyMapper.FromHook(vk, scanCode, hookFlags);
        MappedKeyInput mapped = Win32KeyMapper.ToSendInput(captured.VirtualKey, captured.ScanCode, captured.Flags);

        Assert.Equal(vk, mapped.VirtualKey);
        Assert.Equal(scanCode, mapped.ScanCode);
        Assert.Equal(expectedSendFlags, mapped.Flags);
    }

    [Fact]
    public void WinPlusHShortcut_PreservesSequenceAccurately()
    {
        KeyboardInputEvent winDown = Win32KeyMapper.FromHook(
            Win32KeyMapper.VkLWin,
            scanCode: 0x5B,
            hookFlags: Win32KeyMapper.LlkhfExtended);
        KeyboardInputEvent hDown = Win32KeyMapper.FromHook(
            vkCode: 0x48,
            scanCode: 0x23,
            hookFlags: 0);
        KeyboardInputEvent hUp = Win32KeyMapper.FromHook(
            vkCode: 0x48,
            scanCode: 0x23,
            hookFlags: Win32KeyMapper.LlkhfUp,
            isKeyUpMessage: true);
        KeyboardInputEvent winUp = Win32KeyMapper.FromHook(
            Win32KeyMapper.VkLWin,
            scanCode: 0x5B,
            hookFlags: Win32KeyMapper.LlkhfExtended | Win32KeyMapper.LlkhfUp,
            isKeyUpMessage: true);

        Assert.Equal(
            new MappedKeyInput(Win32KeyMapper.VkLWin, 0x5B, Win32KeyMapper.KeyEventfExtendedKey),
            Win32KeyMapper.ToSendInput(winDown.VirtualKey, winDown.ScanCode, winDown.Flags));
        Assert.Equal(
            new MappedKeyInput(0x48, 0x23, 0u),
            Win32KeyMapper.ToSendInput(hDown.VirtualKey, hDown.ScanCode, hDown.Flags));
        Assert.Equal(
            new MappedKeyInput(0x48, 0x23, Win32KeyMapper.KeyEventfKeyUp),
            Win32KeyMapper.ToSendInput(hUp.VirtualKey, hUp.ScanCode, hUp.Flags));
        Assert.Equal(
            new MappedKeyInput(
                Win32KeyMapper.VkLWin,
                0x5B,
                Win32KeyMapper.KeyEventfExtendedKey | Win32KeyMapper.KeyEventfKeyUp),
            Win32KeyMapper.ToSendInput(winUp.VirtualKey, winUp.ScanCode, winUp.Flags));
    }

    [Fact]
    public void IsInjected_DetectsInjectedFlags()
    {
        Assert.False(Win32KeyMapper.IsInjected(0));
        Assert.False(Win32KeyMapper.IsInjected(Win32KeyMapper.LlkhfExtended | Win32KeyMapper.LlkhfUp));
        Assert.True(Win32KeyMapper.IsInjected(Win32KeyMapper.LlkhfInjected));
        Assert.True(Win32KeyMapper.IsInjected(Win32KeyMapper.LlkhfLowerIlInjected));
    }
}
