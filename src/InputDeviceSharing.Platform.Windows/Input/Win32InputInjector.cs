using System.Runtime.InteropServices;
using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Platform.Windows.Native;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Platform.Windows.Input;

/// <summary>
/// Win32 <c>SendInput</c> によるマウス・キーボード入力注入実装。
/// 押下中キーを <see cref="PressedKeyTracker"/> で追跡し、<see cref="ReleaseAllPressedKeys"/> で一括解放する。
/// </summary>
public sealed class Win32InputInjector : IInputInjector
{
    private readonly PressedKeyTracker _pressedKeyTracker = new();

    public unsafe void InjectMouseMoveAbsolute(int x, int y)
    {
        int virtualLeft = NativeMethods.GetSystemMetrics(NativeMethods.SmXVirtualScreen);
        int virtualTop = NativeMethods.GetSystemMetrics(NativeMethods.SmYVirtualScreen);
        int virtualWidth = NativeMethods.GetSystemMetrics(NativeMethods.SmCxVirtualScreen);
        int virtualHeight = NativeMethods.GetSystemMetrics(NativeMethods.SmCyVirtualScreen);

        if (virtualWidth <= 0 || virtualHeight <= 0)
        {
            return;
        }

        (int normalizedX, int normalizedY) = VirtualDesktopCoordinateMapper.MapToAbsolute(
            x,
            y,
            virtualLeft,
            virtualTop,
            virtualWidth,
            virtualHeight);

        NativeMethods.INPUT input = new()
        {
            Type = NativeMethods.InputMouse,
            U = new NativeMethods.INPUTUNION
            {
                Mi = new NativeMethods.MOUSEINPUT
                {
                    Dx = normalizedX,
                    Dy = normalizedY,
                    DwFlags = NativeMethods.MouseEventfMove
                              | NativeMethods.MouseEventfAbsolute
                              | NativeMethods.MouseEventfVirtualDesk,
                },
            },
        };

        _ = NativeMethods.SendInput(1, &input, Marshal.SizeOf<NativeMethods.INPUT>());
    }

    public unsafe void InjectMouseMoveRelative(int deltaX, int deltaY)
    {
        if (deltaX == 0 && deltaY == 0)
        {
            return;
        }

        NativeMethods.INPUT input = new()
        {
            Type = NativeMethods.InputMouse,
            U = new NativeMethods.INPUTUNION
            {
                Mi = new NativeMethods.MOUSEINPUT
                {
                    Dx = deltaX,
                    Dy = deltaY,
                    DwFlags = NativeMethods.MouseEventfMove,
                },
            },
        };

        _ = NativeMethods.SendInput(1, &input, Marshal.SizeOf<NativeMethods.INPUT>());
    }

    public unsafe void InjectMouseButton(MouseButton button, bool isDown)
    {
        (uint flags, uint mouseData) = button switch
        {
            MouseButton.Left => (isDown ? NativeMethods.MouseEventfLeftDown : NativeMethods.MouseEventfLeftUp, 0u),
            MouseButton.Right => (isDown ? NativeMethods.MouseEventfRightDown : NativeMethods.MouseEventfRightUp, 0u),
            MouseButton.Middle => (isDown ? NativeMethods.MouseEventfMiddleDown : NativeMethods.MouseEventfMiddleUp, 0u),
            MouseButton.XButton1 => (isDown ? NativeMethods.MouseEventfXDown : NativeMethods.MouseEventfXUp, NativeMethods.XButton1),
            MouseButton.XButton2 => (isDown ? NativeMethods.MouseEventfXDown : NativeMethods.MouseEventfXUp, NativeMethods.XButton2),
            _ => throw new ArgumentOutOfRangeException(nameof(button), button, "Unsupported mouse button."),
        };

        NativeMethods.INPUT input = new()
        {
            Type = NativeMethods.InputMouse,
            U = new NativeMethods.INPUTUNION
            {
                Mi = new NativeMethods.MOUSEINPUT
                {
                    MouseData = mouseData,
                    DwFlags = flags,
                },
            },
        };

        _ = NativeMethods.SendInput(1, &input, Marshal.SizeOf<NativeMethods.INPUT>());
    }

    public unsafe void InjectMouseWheel(int deltaX, int deltaY)
    {
        NativeMethods.INPUT* inputs = stackalloc NativeMethods.INPUT[2];
        int count = 0;

        if (deltaY != 0)
        {
            inputs[count++] = new NativeMethods.INPUT
            {
                Type = NativeMethods.InputMouse,
                U = new NativeMethods.INPUTUNION
                {
                    Mi = new NativeMethods.MOUSEINPUT
                    {
                        MouseData = unchecked((uint)deltaY),
                        DwFlags = NativeMethods.MouseEventfWheel,
                    },
                },
            };
        }

        if (deltaX != 0)
        {
            inputs[count++] = new NativeMethods.INPUT
            {
                Type = NativeMethods.InputMouse,
                U = new NativeMethods.INPUTUNION
                {
                    Mi = new NativeMethods.MOUSEINPUT
                    {
                        MouseData = unchecked((uint)deltaX),
                        DwFlags = NativeMethods.MouseEventfHWheel,
                    },
                },
            };
        }

        if (count > 0)
        {
            _ = NativeMethods.SendInput((uint)count, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
        }
    }

    public unsafe void InjectKey(ushort virtualKey, ushort scanCode, KeyFlags flags)
    {
        _pressedKeyTracker.Record(virtualKey, scanCode, flags);

        MappedKeyInput mapped = Win32KeyMapper.ToSendInput(virtualKey, scanCode, flags);

        NativeMethods.INPUT input = new()
        {
            Type = NativeMethods.InputKeyboard,
            U = new NativeMethods.INPUTUNION
            {
                Ki = new NativeMethods.KEYBDINPUT
                {
                    WVk = mapped.VirtualKey,
                    WScan = mapped.ScanCode,
                    DwFlags = mapped.Flags,
                },
            },
        };

        _ = NativeMethods.SendInput(1, &input, Marshal.SizeOf<NativeMethods.INPUT>());
    }

    public unsafe void ReleaseAllPressedKeys()
    {
        IReadOnlyList<PressedKey> keys = _pressedKeyTracker.DrainPressedKeys();
        if (keys.Count == 0)
        {
            return;
        }

        int inputSize = Marshal.SizeOf<NativeMethods.INPUT>();

        if (keys.Count <= 32)
        {
            NativeMethods.INPUT* stackInputs = stackalloc NativeMethods.INPUT[keys.Count];
            for (int i = 0; i < keys.Count; i++)
            {
                stackInputs[i] = BuildKeyUpInput(keys[i]);
            }

            _ = NativeMethods.SendInput((uint)keys.Count, stackInputs, inputSize);
            return;
        }

        var heapInputs = new NativeMethods.INPUT[keys.Count];
        for (int i = 0; i < keys.Count; i++)
        {
            heapInputs[i] = BuildKeyUpInput(keys[i]);
        }

        fixed (NativeMethods.INPUT* ptr = heapInputs)
        {
            _ = NativeMethods.SendInput((uint)heapInputs.Length, ptr, inputSize);
        }
    }

    private static NativeMethods.INPUT BuildKeyUpInput(PressedKey key)
    {
        KeyFlags flags = KeyFlags.KeyUp | (key.IsExtended ? KeyFlags.Extended : KeyFlags.None);
        MappedKeyInput mapped = Win32KeyMapper.ToSendInput(key.VirtualKey, key.ScanCode, flags);

        return new NativeMethods.INPUT
        {
            Type = NativeMethods.InputKeyboard,
            U = new NativeMethods.INPUTUNION
            {
                Ki = new NativeMethods.KEYBDINPUT
                {
                    WVk = mapped.VirtualKey,
                    WScan = mapped.ScanCode,
                    DwFlags = mapped.Flags,
                },
            },
        };
    }
}
