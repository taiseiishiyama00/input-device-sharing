namespace InputDeviceSharing.Core.Abstractions;

public readonly record struct PointInt(int X, int Y);

public readonly record struct MonitorRect(int Left, int Top, int Right, int Bottom, bool IsPrimary)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

public enum MouseButton : byte
{
    Left = 0,
    Right = 1,
    Middle = 2,
    XButton1 = 3,
    XButton2 = 4,
}

[Flags]
public enum KeyFlags : ushort
{
    None = 0,
    Extended = 1 << 0,
    KeyUp = 1 << 1,
}

public readonly record struct MouseMoveEvent(int X, int Y, int DeltaX, int DeltaY);
public readonly record struct MouseButtonEvent(MouseButton Button, bool IsDown);
public readonly record struct MouseWheelEvent(int DeltaX, int DeltaY);
public readonly record struct KeyboardInputEvent(ushort VirtualKey, ushort ScanCode, KeyFlags Flags);

public interface IInputCapture : IDisposable
{
    event Action<MouseMoveEvent>? MouseMoved;
    event Action<MouseButtonEvent>? MouseButtonChanged;
    event Action<MouseWheelEvent>? MouseWheelScrolled;
    event Action<KeyboardInputEvent>? KeyChanged;
    event Action? EmergencyReturnTriggered;

    void Start();
    void Stop();
    void SetSuppressLocalInput(bool suppress);
}

public interface IInputInjector
{
    void InjectMouseMoveAbsolute(int x, int y);
    void InjectMouseMoveRelative(int deltaX, int deltaY);
    void InjectMouseButton(MouseButton button, bool isDown);
    void InjectMouseWheel(int deltaX, int deltaY);
    void InjectKey(ushort virtualKey, ushort scanCode, KeyFlags flags);
    void ReleaseAllPressedKeys();
}

public interface IDisplayTopologyProvider
{
    IReadOnlyList<MonitorRect> GetMonitors();
    PointInt GetCursorPosition();
    void SetCursorPosition(PointInt position);
}
