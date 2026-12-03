using System.Threading.Channels;
using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Core.Topology;
using InputDeviceSharing.Protocol;
using InputDeviceSharing.Transport;

namespace InputDeviceSharing.Core.Routing;

/// <summary>
/// ホスト PC 側の入力キャプチャ・ディスプレイ構成・トランスポートセッションを統合するセッションルーター。
/// 例外・切断・緊急復帰時には必ずローカル入力抑止を解除するフェイルセーフを保証する。
/// </summary>
public sealed class HostSessionRouter : IAsyncDisposable
{
    public static readonly TimeSpan DefaultReentryCooldown = TimeSpan.FromMilliseconds(150);

    private readonly IInputCapture _capture;
    private readonly IDisplayTopologyProvider _displayTopology;
    private readonly ITransportSession _session;
    private readonly RoutingStateMachine _stateMachine;
    private readonly TimeSpan _reentryCooldown;
    private readonly TimeProvider _timeProvider;
    private readonly Func<ProtocolMessage, CancellationToken, Task>? _additionalMessageHandler;
    private readonly Lock _sync = new();
    private readonly Channel<ProtocolMessage> _outgoingChannel = Channel.CreateUnbounded<ProtocolMessage>(
        new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });

    private CancellationTokenSource? _cts;
    private Task? _sendLoopTask;
    private Task? _receiveLoopTask;
    private readonly bool _emitAudioGateMessages;
    private RoutingState _publishedState;
    private PeerId? _publishedActivePeerId;
    private DateTimeOffset _reentryBlockedUntilUtc = DateTimeOffset.MinValue;
    private long _forwardedEventCount;
    private bool _started;
    private int _disposed;

    public HostSessionRouter(
        IInputCapture capture,
        IDisplayTopologyProvider displayTopology,
        ITransportSession session,
        PeerLinkConfig peerLink,
        TimeSpan? reentryCooldown = null,
        TimeProvider? timeProvider = null,
        Func<ProtocolMessage, CancellationToken, Task>? additionalMessageHandler = null,
        bool emitAudioGateMessages = true)
        : this(
            capture,
            displayTopology,
            session,
            new RoutingStateMachine(peerLink),
            reentryCooldown,
            timeProvider,
            additionalMessageHandler,
            emitAudioGateMessages)
    {
    }

    public HostSessionRouter(
        IInputCapture capture,
        IDisplayTopologyProvider displayTopology,
        ITransportSession session,
        IReadOnlyList<PeerLinkConfig> peerLinks,
        TimeSpan? reentryCooldown = null,
        TimeProvider? timeProvider = null,
        Func<ProtocolMessage, CancellationToken, Task>? additionalMessageHandler = null,
        bool emitAudioGateMessages = true)
        : this(
            capture,
            displayTopology,
            session,
            new RoutingStateMachine(peerLinks),
            reentryCooldown,
            timeProvider,
            additionalMessageHandler,
            emitAudioGateMessages)
    {
    }

    public HostSessionRouter(
        IInputCapture capture,
        IDisplayTopologyProvider displayTopology,
        ITransportSession session,
        RoutingStateMachine stateMachine,
        TimeSpan? reentryCooldown = null,
        TimeProvider? timeProvider = null,
        Func<ProtocolMessage, CancellationToken, Task>? additionalMessageHandler = null,
        bool emitAudioGateMessages = true)
    {
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));
        _displayTopology = displayTopology ?? throw new ArgumentNullException(nameof(displayTopology));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _stateMachine = stateMachine ?? throw new ArgumentNullException(nameof(stateMachine));
        _reentryCooldown = reentryCooldown ?? DefaultReentryCooldown;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _additionalMessageHandler = additionalMessageHandler;
        _emitAudioGateMessages = emitAudioGateMessages;
        _publishedState = _stateMachine.State;
        _publishedActivePeerId = _stateMachine.ActiveRemotePeerId;
    }

    public long ForwardedEventCount => Interlocked.Read(ref _forwardedEventCount);

    public RoutingState CurrentState
    {
        get
        {
            lock (_sync)
            {
                return _publishedState;
            }
        }
    }

    public PeerId? ActiveRemotePeerId
    {
        get
        {
            lock (_sync)
            {
                return _publishedActivePeerId;
            }
        }
    }

    public event Action<RoutingState, PeerId?>? StateChanged;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        RoutingState initialState;
        PeerId? initialPeer;
        bool stateChanged;

        lock (_sync)
        {
            if (_started)
            {
                throw new InvalidOperationException("HostSessionRouter はすでに開始されています。");
            }

            _started = true;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            var prevState = _publishedState;
            var prevPeer = _publishedActivePeerId;
            if (_session.IsConnected)
            {
                _stateMachine.OnPeerConnected(_session.RemotePeerId);
            }

            initialState = _stateMachine.State;
            initialPeer = _stateMachine.ActiveRemotePeerId;
            _publishedState = initialState;
            _publishedActivePeerId = initialPeer;
            stateChanged = initialState != prevState || initialPeer != prevPeer;
        }

        _capture.MouseMoved += OnMouseMoved;
        _capture.MouseButtonChanged += OnMouseButtonChanged;
        _capture.MouseWheelScrolled += OnMouseWheelScrolled;
        _capture.KeyChanged += OnKeyChanged;
        _capture.EmergencyReturnTriggered += OnEmergencyReturnTriggered;
        _session.Disconnected += OnSessionDisconnected;

        try
        {
            _capture.Start();
        }
        catch
        {
            UnsubscribeEvents();
            SafeUnsuppressLocalInput();
            lock (_sync)
            {
                _started = false;
            }

            throw;
        }

        var token = _cts.Token;
        _sendLoopTask = Task.Run(() => RunSendLoopAsync(token), CancellationToken.None);
        _receiveLoopTask = Task.Run(() => RunReceiveLoopAsync(token), CancellationToken.None);

        if (stateChanged)
        {
            RaiseStateChanged(initialState, initialPeer);
        }

        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        UnsubscribeEvents();
        SafeUnsuppressLocalInput();

        _outgoingChannel.Writer.TryComplete();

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

        await AwaitBackgroundTaskSafeAsync(_sendLoopTask).ConfigureAwait(false);
        await AwaitBackgroundTaskSafeAsync(_receiveLoopTask).ConfigureAwait(false);

        SafeUnsuppressLocalInput();
        SafeStopCapture();

        cts?.Dispose();
    }

    private void OnMouseMoved(MouseMoveEvent e)
    {
        try
        {
            RoutingState currentState;
            lock (_sync)
            {
                currentState = _stateMachine.State;
            }

            if (currentState == RoutingState.RemoteActive)
            {
                if (e.DeltaX != 0 || e.DeltaY != 0)
                {
                    Interlocked.Increment(ref _forwardedEventCount);
                    _outgoingChannel.Writer.TryWrite(new MouseMoveRelativeMessage(e.DeltaX, e.DeltaY));
                }

                return;
            }

            if (currentState != RoutingState.LocalActive)
            {
                return;
            }

            var nowUtc = _timeProvider.GetUtcNow();
            lock (_sync)
            {
                if (nowUtc < _reentryBlockedUntilUtc)
                {
                    return;
                }
            }

            var monitors = _displayTopology.GetMonitors();
            FocusEnterMessage? enterMessage;
            RoutingState newState;
            PeerId? newPeer;

            lock (_sync)
            {
                if (!_stateMachine.TryHandleLocalCursorMove(new PointInt(e.X, e.Y), monitors, out enterMessage))
                {
                    return;
                }

                newState = _stateMachine.State;
                newPeer = _stateMachine.ActiveRemotePeerId;
            }

            var anchor = DisplayTopologyMapper.GetAnchorPosition(monitors);
            _capture.SetSuppressLocalInput(true, anchor);

            _outgoingChannel.Writer.TryWrite(enterMessage);
            if (_emitAudioGateMessages)
            {
                _outgoingChannel.Writer.TryWrite(new AudioGateMessage(enterMessage.TargetPeerId, true));
            }
            PublishStateAndNotify(newState, newPeer);
        }
        catch (Exception)
        {
            TriggerFailSafeOnFault();
        }
    }

    private void OnMouseButtonChanged(MouseButtonEvent e)
    {
        try
        {
            if (!IsInternalRemoteActive())
            {
                return;
            }

            _outgoingChannel.Writer.TryWrite(new MouseButtonMessage(e.Button, e.IsDown));
        }
        catch (Exception)
        {
            TriggerFailSafeOnFault();
        }
    }

    private void OnMouseWheelScrolled(MouseWheelEvent e)
    {
        try
        {
            if (!IsInternalRemoteActive())
            {
                return;
            }

            _outgoingChannel.Writer.TryWrite(new MouseWheelMessage(e.DeltaX, e.DeltaY));
        }
        catch (Exception)
        {
            TriggerFailSafeOnFault();
        }
    }

    private void OnKeyChanged(KeyboardInputEvent e)
    {
        try
        {
            if (!IsInternalRemoteActive())
            {
                return;
            }

            _outgoingChannel.Writer.TryWrite(new KeyEventMessage(e.VirtualKey, e.ScanCode, e.Flags));
        }
        catch (Exception)
        {
            TriggerFailSafeOnFault();
        }
    }

    private void OnEmergencyReturnTriggered()
    {
        // 最優先: いかなるネットワーク I/O やロックよりも先に同期的にローカル入力抑止を解除する。
        SafeUnsuppressLocalInput();

        PeerId? previousPeer;
        RoutingState newState;
        PeerId? newPeer;

        lock (_sync)
        {
            previousPeer = _stateMachine.TriggerEmergencyReturn();
            newState = _stateMachine.State;
            newPeer = _stateMachine.ActiveRemotePeerId;
            _reentryBlockedUntilUtc = _timeProvider.GetUtcNow() + _reentryCooldown;
        }

        PublishStateAndNotify(newState, newPeer);

        // ベストエフォートでキー全解放と音声ゲート解除を送出する。
        _outgoingChannel.Writer.TryWrite(new ReleaseAllKeysMessage());
        if (_emitAudioGateMessages && previousPeer is { } peerId)
        {
            _outgoingChannel.Writer.TryWrite(new AudioGateMessage(peerId, false));
        }
    }

    private void OnSessionDisconnected(string reason)
    {
        RoutingState newState;
        PeerId? newPeer;
        bool mustRelease;

        lock (_sync)
        {
            mustRelease = _stateMachine.OnPeerDisconnected(_session.RemotePeerId);
            newState = _stateMachine.State;
            newPeer = _stateMachine.ActiveRemotePeerId;
        }

        if (mustRelease || newState != RoutingState.RemoteActive)
        {
            SafeUnsuppressLocalInput();
        }

        PublishStateAndNotify(newState, newPeer);
    }

    private async Task RunSendLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var message in _outgoingChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await _session.SendAsync(message, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            TriggerFailSafeOnFault();
        }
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
            TriggerFailSafeOnFault();
        }
        finally
        {
            if (IsInternalRemoteActive())
            {
                TriggerFailSafeOnFault();
            }
        }
    }

    private async Task HandleIncomingMessageAsync(ProtocolMessage message, CancellationToken cancellationToken)
    {
        if (message is not FocusReturnMessage focusReturn)
        {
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
                    // クリップボード等の補助ハンドラ失敗で入力ルーティングやロックアウト防止機構を壊さない。
                }
            }

            return;
        }

        var monitors = _displayTopology.GetMonitors();
        PointInt returnCursorPosition;
        RoutingState newState;
        PeerId? newPeer;

        lock (_sync)
        {
            if (!_stateMachine.HandleFocusReturn(focusReturn, monitors, out returnCursorPosition))
            {
                return;
            }

            newState = _stateMachine.State;
            newPeer = _stateMachine.ActiveRemotePeerId;
            _reentryBlockedUntilUtc = _timeProvider.GetUtcNow() + _reentryCooldown;
        }

        _capture.SetSuppressLocalInput(false);
        _displayTopology.SetCursorPosition(returnCursorPosition);
        if (_emitAudioGateMessages)
        {
            _outgoingChannel.Writer.TryWrite(new AudioGateMessage(focusReturn.SourcePeerId, false));
        }
        PublishStateAndNotify(newState, newPeer);
    }

    private void TriggerFailSafeOnFault()
    {
        SafeUnsuppressLocalInput();
        SafeStopCapture();

        RoutingState newState;
        PeerId? newPeer;

        lock (_sync)
        {
            _stateMachine.OnPeerDisconnected(_session.RemotePeerId);
            newState = _stateMachine.State;
            newPeer = _stateMachine.ActiveRemotePeerId;
        }

        _outgoingChannel.Writer.TryComplete();

        var cts = _cts;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        PublishStateAndNotify(newState, newPeer);
    }

    private bool IsInternalRemoteActive()
    {
        lock (_sync)
        {
            return _stateMachine.State == RoutingState.RemoteActive;
        }
    }

    private void PublishStateAndNotify(RoutingState newState, PeerId? newPeer)
    {
        bool changed;
        lock (_sync)
        {
            changed = _publishedState != newState || _publishedActivePeerId != newPeer;
            _publishedState = newState;
            _publishedActivePeerId = newPeer;
        }

        if (changed)
        {
            RaiseStateChanged(newState, newPeer);
        }
    }

    private void UnsubscribeEvents()
    {
        _capture.MouseMoved -= OnMouseMoved;
        _capture.MouseButtonChanged -= OnMouseButtonChanged;
        _capture.MouseWheelScrolled -= OnMouseWheelScrolled;
        _capture.KeyChanged -= OnKeyChanged;
        _capture.EmergencyReturnTriggered -= OnEmergencyReturnTriggered;
        _session.Disconnected -= OnSessionDisconnected;
    }

    private void SafeUnsuppressLocalInput()
    {
        try
        {
            _capture.SetSuppressLocalInput(false);
        }
        catch (Exception)
        {
        }
    }

    private void SafeStopCapture()
    {
        try
        {
            _capture.Stop();
        }
        catch (Exception)
        {
        }
    }

    private void RaiseStateChanged(RoutingState state, PeerId? activePeerId)
    {
        StateChanged?.Invoke(state, activePeerId);
    }

    private static async Task AwaitBackgroundTaskSafeAsync(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }
}
