using InputDeviceSharing.Core.Abstractions;

namespace InputDeviceSharing.Core.Tests.Fakes;

internal sealed class FakeDisplayTopologyProvider : IDisplayTopologyProvider
{
    private readonly Lock _sync = new();
    private readonly List<PointInt> _setCursorHistory = [];
    private IReadOnlyList<MonitorRect> _monitors;
    private PointInt _cursorPosition;

    public FakeDisplayTopologyProvider(IReadOnlyList<MonitorRect> monitors, PointInt initialCursor = default)
    {
        _monitors = monitors;
        _cursorPosition = initialCursor;
    }

    public IReadOnlyList<PointInt> GetSetCursorHistory()
    {
        lock (_sync) return _setCursorHistory.ToArray();
    }

    public IReadOnlyList<MonitorRect> GetMonitors()
    {
        lock (_sync) return _monitors;
    }

    public void SetMonitors(IReadOnlyList<MonitorRect> monitors)
    {
        lock (_sync) _monitors = monitors;
    }

    public PointInt GetCursorPosition()
    {
        lock (_sync) return _cursorPosition;
    }

    public void SetCursorPosition(PointInt position)
    {
        lock (_sync)
        {
            _cursorPosition = position;
            _setCursorHistory.Add(position);
        }
    }
}
