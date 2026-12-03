using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Core.Tests.Fakes;

internal sealed class FakeInputInjector : IInputInjector
{
    private readonly Lock _sync = new();
    private readonly List<PointInt> _absoluteMoves = [];
    private readonly List<(int DeltaX, int DeltaY)> _relativeMoves = [];
    private readonly List<(MouseButton Button, bool IsDown)> _mouseButtons = [];
    private readonly List<(int DeltaX, int DeltaY)> _mouseWheels = [];
    private readonly List<(ushort VirtualKey, ushort ScanCode, KeyFlags Flags)> _keys = [];
    private int _releaseAllPressedKeysCount;

    public event Action? ActivityRecorded;

    public int ReleaseAllPressedKeysCount
    {
        get { lock (_sync) return _releaseAllPressedKeysCount; }
    }

    public IReadOnlyList<PointInt> GetAbsoluteMoves()
    {
        lock (_sync) return _absoluteMoves.ToArray();
    }

    public IReadOnlyList<(int DeltaX, int DeltaY)> GetRelativeMoves()
    {
        lock (_sync) return _relativeMoves.ToArray();
    }

    public IReadOnlyList<(MouseButton Button, bool IsDown)> GetMouseButtons()
    {
        lock (_sync) return _mouseButtons.ToArray();
    }

    public IReadOnlyList<(int DeltaX, int DeltaY)> GetMouseWheels()
    {
        lock (_sync) return _mouseWheels.ToArray();
    }

    public IReadOnlyList<(ushort VirtualKey, ushort ScanCode, KeyFlags Flags)> GetKeys()
    {
        lock (_sync) return _keys.ToArray();
    }

    public void InjectMouseMoveAbsolute(int x, int y)
    {
        lock (_sync)
        {
            _absoluteMoves.Add(new PointInt(x, y));
        }

        ActivityRecorded?.Invoke();
    }

    public void InjectMouseMoveRelative(int deltaX, int deltaY)
    {
        lock (_sync)
        {
            _relativeMoves.Add((deltaX, deltaY));
        }

        ActivityRecorded?.Invoke();
    }

    public void InjectMouseButton(MouseButton button, bool isDown)
    {
        lock (_sync)
        {
            _mouseButtons.Add((button, isDown));
        }

        ActivityRecorded?.Invoke();
    }

    public void InjectMouseWheel(int deltaX, int deltaY)
    {
        lock (_sync)
        {
            _mouseWheels.Add((deltaX, deltaY));
        }

        ActivityRecorded?.Invoke();
    }

    public void InjectKey(ushort virtualKey, ushort scanCode, KeyFlags flags)
    {
        lock (_sync)
        {
            _keys.Add((virtualKey, scanCode, flags));
        }

        ActivityRecorded?.Invoke();
    }

    public void ReleaseAllPressedKeys()
    {
        lock (_sync)
        {
            _releaseAllPressedKeysCount++;
        }

        ActivityRecorded?.Invoke();
    }
}
