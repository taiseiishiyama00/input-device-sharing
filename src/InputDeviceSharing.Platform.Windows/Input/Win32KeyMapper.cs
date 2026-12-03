using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Platform.Windows.Input;

/// <summary>
/// Win32 <c>SendInput</c> の <c>KEYBDINPUT</c> に渡す変換済みキー情報。
/// </summary>
public readonly record struct MappedKeyInput(ushort VirtualKey, ushort ScanCode, uint Flags);

/// <summary>
/// Win32 低レベルフック (<c>KBDLLHOOKSTRUCT</c>) と <c>SendInput</c> (<c>KEYBDINPUT</c>) 間の
/// 仮想キー・スキャンコード・フラグ変換を行う。
/// 日本語 IME キー（半角/全角 0xF3/0xF4、変換 0x1C、無変換 0x1D）、左右修飾キー、ショートカット（Win+H 等）を欠落なく保持する。
/// </summary>
public static class Win32KeyMapper
{
    // KBDLLHOOKSTRUCT.flags
    public const uint LlkhfExtended = 0x01;
    public const uint LlkhfLowerIlInjected = 0x02;
    public const uint LlkhfInjected = 0x10;
    public const uint LlkhfAltDown = 0x20;
    public const uint LlkhfUp = 0x80;

    // KEYBDINPUT.dwFlags
    public const uint KeyEventfExtendedKey = 0x0001;
    public const uint KeyEventfKeyUp = 0x0002;

    // 日本語キーボード / 修飾キー定数（参照用）
    public const ushort VkConvert = 0x1C;
    public const ushort VkNonConvert = 0x1D;
    public const ushort VkHankakuZenkakuSbcs = 0xF3;
    public const ushort VkHankakuZenkakuDbcs = 0xF4;
    public const ushort VkLWin = 0x5B;
    public const ushort VkRWin = 0x5C;
    public const ushort VkLShift = 0xA0;
    public const ushort VkRShift = 0xA1;
    public const ushort VkLControl = 0xA2;
    public const ushort VkRControl = 0xA3;
    public const ushort VkLMenu = 0xA4;
    public const ushort VkRMenu = 0xA5;

    public static bool IsInjected(uint hookFlags)
        => (hookFlags & (LlkhfInjected | LlkhfLowerIlInjected)) != 0;

    public static KeyFlags FromHookFlags(uint hookFlags, bool isKeyUpMessage = false)
    {
        KeyFlags flags = KeyFlags.None;

        if ((hookFlags & LlkhfExtended) != 0)
        {
            flags |= KeyFlags.Extended;
        }

        if (isKeyUpMessage || (hookFlags & LlkhfUp) != 0)
        {
            flags |= KeyFlags.KeyUp;
        }

        return flags;
    }

    public static KeyboardInputEvent FromHook(uint vkCode, uint scanCode, uint hookFlags, bool isKeyUpMessage = false)
    {
        ushort vk = unchecked((ushort)vkCode);
        ushort scan = unchecked((ushort)scanCode);
        KeyFlags flags = FromHookFlags(hookFlags, isKeyUpMessage);
        return new KeyboardInputEvent(vk, scan, flags);
    }

    public static uint ToSendInputFlags(KeyFlags flags)
    {
        uint nativeFlags = 0;

        if ((flags & KeyFlags.Extended) != 0)
        {
            nativeFlags |= KeyEventfExtendedKey;
        }

        if ((flags & KeyFlags.KeyUp) != 0)
        {
            nativeFlags |= KeyEventfKeyUp;
        }

        return nativeFlags;
    }

    /// <summary>
    /// プロトコルのキー情報を <c>SendInput</c> 用の <see cref="MappedKeyInput"/> へ変換する。
    /// <c>KEYEVENTF_SCANCODE</c> は付与せず <c>wVk</c> と <c>wScan</c> の両方をそのまま渡すことで、
    /// 日本語 IME キー（0xF3/0xF4/0x1C/0x1D）や左右修飾キー、Win+H を正確に再現する。
    /// </summary>
    public static MappedKeyInput ToSendInput(ushort virtualKey, ushort scanCode, KeyFlags flags)
        => new(virtualKey, scanCode, ToSendInputFlags(flags));
}
