using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Core.Tests.Fakes;

internal sealed class FakeInputCapture : IInputCapture
{
    private readonly Lock _sync = new();
    private readonly List<(bool Suppress, PointInt? Anchor)> _suppressHistory = [];
    private bool _isStarted;
    private int _startCount;
    private int _stopCount;
    private bool _isSuppressingLocalInput;
    private PointInt? _lastAnchorPosition;

    public event Action<MouseMoveEvent>? MouseMoved;
    public event Action<MouseButtonEvent>? MouseButtonChanged;
    public event Action<MouseWheelEvent>? MouseWheelScrolled;
    public event Action<KeyboardInputEvent>? KeyChanged;
    public event Action? EmergencyReturnTriggered;

    public Action<bool, PointInt?>? OnSuppressChanged { get; set; }

    public bool IsStarted
    {
        get { lock (_sync) return _isStarted; }
    }

    public int StartCount
    {
        get { lock (_sync) return _startCount; }
    }

    public int StopCount
    {
        get { lock (_sync) return _stopCount; }
    }

    public bool IsSuppressingLocalInput
    {
        get { lock (_sync) return _isSuppressingLocalInput; }
    }

    public PointInt? LastAnchorPosition
    {
        get { lock (_sync) return _lastAnchorPosition; }
    }

    public IReadOnlyList<(bool Suppress, PointInt? Anchor)> GetSuppressHistory()
    {
        lock (_sync)
        {
            return _suppressHistory.ToArray();
        }
    }

    public void Start()
    {
        lock (_sync)
        {
            _isStarted = true;
            _startCount++;
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            _isStarted = false;
            _stopCount++;
        }
    }

    public void SetSuppressLocalInput(bool suppress, PointInt? anchorPosition = null)
    {
        lock (_sync)
        {
            _isSuppressingLocalInput = suppress;
            _lastAnchorPosition = anchorPosition;
            _suppressHistory.Add((suppress, anchorPosition));
        }

        OnSuppressChanged?.Invoke(suppress, anchorPosition);
    }

    public void SimulateMouseMove(int x, int y, int deltaX = 0, int deltaY = 0) =>
        MouseMoved?.Invoke(new MouseMoveEvent(x, y, deltaX, deltaY));

    public void SimulateMouseButton(MouseButton button, bool isDown) =>
        MouseButtonChanged?.Invoke(new MouseButtonEvent(button, isDown));

    public void SimulateMouseWheel(int deltaX, int deltaY) =>
        MouseWheelScrolled?.Invoke(new MouseWheelEvent(deltaX, deltaY));

    public void SimulateKey(ushort virtualKey, ushort scanCode, KeyFlags flags) =>
        KeyChanged?.Invoke(new KeyboardInputEvent(virtualKey, scanCode, flags));

    public void SimulateEmergencyReturn() =>
        EmergencyReturnTriggered?.Invoke();

    public void Dispose()
    {
        Stop();
    }
}
