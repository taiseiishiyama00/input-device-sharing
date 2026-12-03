using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Core.Topology;
using InputDeviceSharing.Protocol;
using InputDeviceSharing.Transport;

namespace InputDeviceSharing.Core.Routing;

/// <summary>
/// 子 PC 側の入力注入・ディスプレイ構成・トランスポートセッションを統合するセッションルーター。
/// フォーカス離脱・切断・例外・破棄時には必ず押下中キーを全解放する。
/// </summary>
public sealed class ClientSessionRouter : IAsyncDisposable
{
    private readonly IInputInjector _injector;
    private readonly IDisplayTopologyProvider _displayTopology;
    private readonly ITransportSession _session;
    private readonly Func<ProtocolMessage, CancellationToken, Task>? _additionalMessageHandler;
    private readonly Lock _sync = new();

    private CancellationTokenSource? _cts;
    private Task? _receiveLoopTask;
    private bool _started;
    private int _disposed;

    private bool _isReceivingFocus;
    private PointInt _virtualCursor;
    private ScreenEdge _returnEdge;

    public ClientSessionRouter(
        IInputInjector injector,
        IDisplayTopologyProvider displayTopology,
        ITransportSession session,
        Func<ProtocolMessage, CancellationToken, Task>? additionalMessageHandler = null)
    {
        _injector = injector ?? throw new ArgumentNullException(nameof(injector));
        _displayTopology = displayTopology ?? throw new ArgumentNullException(nameof(displayTopology));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _additionalMessageHandler = additionalMessageHandler;
    }

    public bool IsReceivingFocus
    {
        get
        {
            lock (_sync)
            {
                return _isReceivingFocus;
            }
        }
    }

    public event Action<bool>? FocusActiveChanged;

    public event Action<PointInt>? RemoteCursorMoved;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        lock (_sync)
        {
            if (_started)
            {
                throw new InvalidOperationException("ClientSessionRouter はすでに開始されています。");
            }

            _started = true;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        }

        _session.Disconnected += OnSessionDisconnected;

        var token = _cts.Token;
        _receiveLoopTask = Task.Run(() => RunReceiveLoopAsync(token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _session.Disconnected -= OnSessionDisconnected;

        var cts = _cts;
        if (cts is not null)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (_receiveLoopTask is not null)
        {
            try
            {
                await _receiveLoopTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        ReleaseKeysAndDeactivate();
        cts?.Dispose();
    }

    private void OnSessionDisconnected(string reason)
    {
        ReleaseKeysAndDeactivate();
    }

    private async Task RunReceiveLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var message in _session.ReceiveAsync(cancellationToken).ConfigureAwait(false))
            {
                await HandleIncomingMessageAsync(message, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
        }
        finally
        {
            ReleaseKeysAndDeactivate();
        }
    }

    private async Task HandleIncomingMessageAsync(ProtocolMessage message, CancellationToken cancellationToken)
    {
        switch (message)
        {
            case FocusEnterMessage focusEnter:
                HandleFocusEnter(focusEnter);
                break;

            case MouseMoveRelativeMessage move:
                await HandleMouseMoveRelativeAsync(move, cancellationToken).ConfigureAwait(false);
                break;

            case MouseButtonMessage button:
                if (IsReceivingFocus)
                {
                    _injector.InjectMouseButton(button.Button, button.IsDown);
                }

                break;

            case MouseWheelMessage wheel:
                if (IsReceivingFocus)
                {
                    _injector.InjectMouseWheel(wheel.DeltaX, wheel.DeltaY);
                }

                break;

            case KeyEventMessage key:
                if (IsReceivingFocus)
                {
                    _injector.InjectKey(key.VirtualKey, key.ScanCode, key.Flags);
                }

                break;

            case ReleaseAllKeysMessage:
                ReleaseKeysAndDeactivate();
                break;

            default:
                if (_additionalMessageHandler is { } handler)
                {
                    try
                    {
                        await handler(message, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        // クリップボード等の補助ハンドラ失敗で入力注入やキー解放を妨げない。
                    }
                }

                break;
        }
    }

    private void HandleFocusEnter(FocusEnterMessage focusEnter)
    {
        if (focusEnter.TargetPeerId.IsValid &&
            _session.LocalPeerId.IsValid &&
            focusEnter.TargetPeerId != _session.LocalPeerId)
        {
            return;
        }

        var monitors = _displayTopology.GetMonitors();
        var entryPosition = DisplayTopologyMapper.MapEntryPosition(
            monitors,
            focusEnter.EntryEdge,
            focusEnter.NormalizedPosition);

        _injector.InjectMouseMoveAbsolute(entryPosition.X, entryPosition.Y);

        bool changed;
        lock (_sync)
        {
            _virtualCursor = entryPosition;
            _returnEdge = focusEnter.EntryEdge;
            changed = !_isReceivingFocus;
            _isReceivingFocus = true;
        }

        if (changed)
        {
            FocusActiveChanged?.Invoke(true);
        }

        RemoteCursorMoved?.Invoke(entryPosition);
    }

    private async Task HandleMouseMoveRelativeAsync(
        MouseMoveRelativeMessage move,
        CancellationToken cancellationToken)
    {
        PointInt currentCursor;
        ScreenEdge returnEdge;

        lock (_sync)
        {
            if (!_isReceivingFocus)
            {
                return;
            }

            currentCursor = _virtualCursor;
            returnEdge = _returnEdge;
        }

        var monitors = _displayTopology.GetMonitors();
        var candidate = new PointInt(currentCursor.X + move.DeltaX, currentCursor.Y + move.DeltaY);

        if (DisplayTopologyMapper.TryDetectEdgeCross(monitors, returnEdge, candidate, out var normalizedPosition))
        {
            ReleaseKeysAndDeactivate();

            var returnMessage = new FocusReturnMessage(_session.LocalPeerId, returnEdge, normalizedPosition);
            await _session.SendAsync(returnMessage, cancellationToken).ConfigureAwait(false);
            return;
        }

        var clamped = DisplayTopologyMapper.ClampToMonitors(monitors, candidate);
        lock (_sync)
        {
            if (!_isReceivingFocus)
            {
                return;
            }

            _virtualCursor = clamped;
        }

        _injector.InjectMouseMoveAbsolute(clamped.X, clamped.Y);
        RemoteCursorMoved?.Invoke(clamped);
    }

    private void ReleaseKeysAndDeactivate()
    {
        try
        {
            _injector.ReleaseAllPressedKeys();
        }
        catch (Exception)
        {
        }

        bool changed;
        lock (_sync)
        {
            changed = _isReceivingFocus;
            _isReceivingFocus = false;
        }

        if (changed)
        {
            FocusActiveChanged?.Invoke(false);
        }
    }
}
