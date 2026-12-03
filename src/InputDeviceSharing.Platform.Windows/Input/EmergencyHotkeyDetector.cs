using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Platform.Windows.Input;

/// <summary>
/// 低レベルキーボードフック内で緊急復帰ホットキー（既定: Ctrl+Alt+Home）を
/// ロックフリー（アトミックビットマスク）で判定する。
/// </summary>
public sealed class EmergencyHotkeyDetector
{
    public const ushort VkControl = 0x11;
    public const ushort VkLControl = 0xA2;
    public const ushort VkRControl = 0xA3;

    public const ushort VkMenu = 0x12;
    public const ushort VkLMenu = 0xA4;
    public const ushort VkRMenu = 0xA5;

    public const ushort VkHome = 0x24;

    private const int BitControl = 1 << 0;
    private const int BitLControl = 1 << 1;
    private const int BitRControl = 1 << 2;
    private const int BitMenu = 1 << 3;
    private const int BitLMenu = 1 << 4;
    private const int BitRMenu = 1 << 5;

    private const int CtrlMask = BitControl | BitLControl | BitRControl;
    private const int AltMask = BitMenu | BitLMenu | BitRMenu;

    private int _pressedMask;

    public bool IsCtrlPressed => (Volatile.Read(ref _pressedMask) & CtrlMask) != 0;

    public bool IsAltPressed => (Volatile.Read(ref _pressedMask) & AltMask) != 0;

    /// <summary>
    /// キーイベントを処理し、Ctrl + Alt 押下中に Home が押下された場合のみ <see langword="true"/> を返す。
    /// </summary>
    public bool ProcessKey(ushort virtualKey, bool isKeyUp)
    {
        int modifierBit = virtualKey switch
        {
            VkControl => BitControl,
            VkLControl => BitLControl,
            VkRControl => BitRControl,
            VkMenu => BitMenu,
            VkLMenu => BitLMenu,
            VkRMenu => BitRMenu,
            _ => 0,
        };

        if (modifierBit != 0)
        {
            if (isKeyUp)
            {
                Interlocked.And(ref _pressedMask, ~modifierBit);
            }
            else
            {
                Interlocked.Or(ref _pressedMask, modifierBit);
            }

            return false;
        }

        if (virtualKey == VkHome && !isKeyUp)
        {
            int mask = Volatile.Read(ref _pressedMask);
            return (mask & CtrlMask) != 0 && (mask & AltMask) != 0;
        }

        return false;
    }

    public bool ProcessKey(ushort virtualKey, KeyFlags flags)
        => ProcessKey(virtualKey, (flags & KeyFlags.KeyUp) != 0);

    public void Reset()
        => Volatile.Write(ref _pressedMask, 0);
}
