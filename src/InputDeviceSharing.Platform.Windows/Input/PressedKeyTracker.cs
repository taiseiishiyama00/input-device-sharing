using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Platform.Windows.Input;

/// <summary>
/// 注入側で現在押下中と追跡されているキー情報。
/// </summary>
public readonly record struct PressedKey(ushort VirtualKey, ushort ScanCode, bool IsExtended);

/// <summary>
/// 現在押下中のキーをスレッドセーフに追跡し、フォーカス離脱・切断時に全キーへ KeyUp を注入できるようにする。
/// </summary>
public sealed class PressedKeyTracker
{
    private readonly Lock _sync = new();
    private readonly Dictionary<(ushort VirtualKey, bool IsExtended), PressedKey> _pressedKeys = [];

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _pressedKeys.Count;
            }
        }
    }

    public void Record(ushort virtualKey, ushort scanCode, KeyFlags flags)
    {
        bool isExtended = (flags & KeyFlags.Extended) != 0;
        bool isKeyUp = (flags & KeyFlags.KeyUp) != 0;
        var key = (virtualKey, isExtended);

        lock (_sync)
        {
            if (isKeyUp)
            {
                _pressedKeys.Remove(key);
            }
            else
            {
                _pressedKeys[key] = new PressedKey(virtualKey, scanCode, isExtended);
            }
        }
    }

    public IReadOnlyList<PressedKey> DrainPressedKeys()
    {
        lock (_sync)
        {
            if (_pressedKeys.Count == 0)
            {
                return Array.Empty<PressedKey>();
            }

            PressedKey[] result = [.. _pressedKeys.Values];
            _pressedKeys.Clear();
            return result;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _pressedKeys.Clear();
        }
    }
}
