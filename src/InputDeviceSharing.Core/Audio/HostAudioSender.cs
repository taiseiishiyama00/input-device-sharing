using System.Buffers;
using System.Diagnostics;
using System.Threading.Channels;
using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Core.Routing;
using InputDeviceSharing.Protocol;
using InputDeviceSharing.Transport;

namespace InputDeviceSharing.Core.Audio;

/// <summary>
/// ホスト PC 側のマイク音声キャプチャと送信ゲート制御を担う送信器。
/// マイク入力は開始時に常時オープンして切替遅延 0 ms を維持しつつ、
/// 非アクティブ時はローカル破棄して子 PC への音声漏洩を完全に防ぐ。
/// </summary>
public sealed class HostAudioSender : IAsyncDisposable
{
    private readonly IMediaSource _mediaSource;
    private readonly IMediaTransport _mediaTransport;
    private readonly ITransportSession _controlSession;
    private readonly IMediaCodec _codec;
    private readonly PeerId _targetPeerId;
    private readonly uint _sessionId;
    private readonly byte _streamId;
    private readonly Lock _sync = new();
    private readonly Channel<AudioGateMessage> _gateChannel = Channel.CreateUnbounded<AudioGateMessage>(
        new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
    private readonly long _startTimestamp = Stopwatch.GetTimestamp();

    private AudioRoutingMode _mode = AudioRoutingMode.FollowCursor;
    private RoutingState _routingState = RoutingState.Disconnected;
    private PeerId? _activeRemotePeerId;
    private bool _isStreaming;
    private uint _sequenceNumber;
    private long _capturedFramesCount;
    private long _sentFramesCount;
    private long _sendErrorCount;

    private CancellationTokenSource? _cts;
    private Task? _captureLoopTask;
    private Task? _gateSendLoopTask;
    private bool _started;
    private int _disposed;

    public HostAudioSender(
        IMediaSource mediaSource,
        IMediaTransport mediaTransport,
        ITransportSession controlSession,
        IMediaCodec codec,
        PeerId targetPeerId,
        uint sessionId,
        byte streamId = 1)
    {
        _mediaSource = mediaSource ?? throw new ArgumentNullException(nameof(mediaSource));
        _mediaTransport = mediaTransport ?? throw new ArgumentNullException(nameof(mediaTransport));
        _controlSession = controlSession ?? throw new ArgumentNullException(nameof(controlSession));
        _codec = codec ?? throw new ArgumentNullException(nameof(codec));
        if (!targetPeerId.IsValid)
        {
            throw new ArgumentException("有効な TargetPeerId を指定してください。", nameof(targetPeerId));
        }

        _targetPeerId = targetPeerId;
        _sessionId = sessionId;
        _streamId = streamId;
    }

    public AudioRoutingMode Mode
    {
        get
        {
            lock (_sync)
            {
                return _mode;
            }
        }
    }

    public bool IsStreaming
    {
        get
        {
            lock (_sync)
            {
                return _isStreaming;
            }
        }
    }

    public long CapturedFramesCount => Interlocked.Read(ref _capturedFramesCount);

    public long SentFramesCount => Interlocked.Read(ref _sentFramesCount);

    public long SendErrorCount => Interlocked.Read(ref _sendErrorCount);

    public event Action<AudioRoutingMode, bool>? StateChanged;

    public void SetMode(AudioRoutingMode mode)
    {
        AudioRoutingMode currentMode;
        bool newStreaming;
        bool modeChanged;
        bool streamingChanged;

        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            modeChanged = _mode != mode;
            _mode = mode;

            newStreaming = ComputeShouldStreamLocked();
            streamingChanged = _isStreaming != newStreaming;
            _isStreaming = newStreaming;
            currentMode = _mode;
        }

        if (streamingChanged)
        {
            _gateChannel.Writer.TryWrite(new AudioGateMessage(_targetPeerId, newStreaming));
        }

        if (modeChanged || streamingChanged)
        {
            StateChanged?.Invoke(currentMode, newStreaming);
        }
    }

    public void SetRoutingState(RoutingState state, PeerId? activeRemotePeerId)
    {
        AudioRoutingMode currentMode;
        bool newStreaming;
        bool streamingChanged;

        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _routingState = state;
            _activeRemotePeerId = activeRemotePeerId;

            newStreaming = ComputeShouldStreamLocked();
            streamingChanged = _isStreaming != newStreaming;
            _isStreaming = newStreaming;
            currentMode = _mode;
        }

        if (streamingChanged)
        {
            _gateChannel.Writer.TryWrite(new AudioGateMessage(_targetPeerId, newStreaming));
            StateChanged?.Invoke(currentMode, newStreaming);
        }
    }

    public async Task StartAsync(string? deviceId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        CancellationTokenSource linkedCts;
        lock (_sync)
        {
            if (_started)
            {
                throw new InvalidOperationException("HostAudioSender はすでに開始されています。");
            }

            _started = true;
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _cts = linkedCts;
        }

        _controlSession.Disconnected += OnControlSessionDisconnected;

        try
        {
            await _mediaSource.StartAsync(deviceId, linkedCts.Token).ConfigureAwait(false);
        }
        catch
        {
            _controlSession.Disconnected -= OnControlSessionDisconnected;
            lock (_sync)
            {
                _started = false;
                _cts = null;
            }

            linkedCts.Dispose();
            throw;
        }

        var token = linkedCts.Token;
        _gateSendLoopTask = Task.Run(() => RunGateSendLoopAsync(token), CancellationToken.None);
        _captureLoopTask = Task.Run(() => RunCaptureLoopAsync(token), CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _controlSession.Disconnected -= OnControlSessionDisconnected;

        AudioRoutingMode currentMode;
        bool wasStreaming;
        lock (_sync)
        {
            wasStreaming = _isStreaming;
            _isStreaming = false;
            currentMode = _mode;
        }

        if (wasStreaming)
        {
            StateChanged?.Invoke(currentMode, false);
        }

        _gateChannel.Writer.TryComplete();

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

        await AwaitBackgroundTaskSafeAsync(_captureLoopTask).ConfigureAwait(false);
        await AwaitBackgroundTaskSafeAsync(_gateSendLoopTask).ConfigureAwait(false);

        if (_controlSession.IsConnected)
        {
            try
            {
                using var gateTimeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
                await _controlSession.SendAsync(
                    new AudioGateMessage(_targetPeerId, false),
                    gateTimeoutCts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        try
        {
            await _mediaSource.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        cts?.Dispose();
    }

    private void OnControlSessionDisconnected(string reason)
    {
        AudioRoutingMode currentMode;
        bool streamingChanged;

        lock (_sync)
        {
            var newStreaming = ComputeShouldStreamLocked();
            streamingChanged = _isStreaming != newStreaming;
            _isStreaming = newStreaming;
            currentMode = _mode;
        }

        if (streamingChanged)
        {
            StateChanged?.Invoke(currentMode, false);
        }
    }

    private bool ComputeShouldStreamLocked()
    {
        if (!_controlSession.IsConnected)
        {
            return false;
        }

        return _mode switch
        {
            AudioRoutingMode.PinToHost => false,
            AudioRoutingMode.PinToClient => true,
            AudioRoutingMode.FollowCursor =>
                _routingState == RoutingState.RemoteActive &&
                _activeRemotePeerId == _targetPeerId,
            _ => false,
        };
    }

    private async Task RunGateSendLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var gateMessage in _gateChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!_controlSession.IsConnected)
                {
                    continue;
                }

                try
                {
                    await _controlSession.SendAsync(gateMessage, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception)
                {
                    // 切断や一時エラーでも音声送信ループを破壊しない（ベストエフォート）。
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
        }
    }

    private async Task RunCaptureLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                await foreach (var frame in _mediaSource.ReadFramesAsync(cancellationToken).ConfigureAwait(false))
                {
                    Interlocked.Increment(ref _capturedFramesCount);

                    if (!IsStreaming || frame.Payload.IsEmpty)
                    {
                        continue;
                    }

                    var rawLength = frame.Payload.Length;
                    var bufferSize = Math.Max(rawLength, ProtocolConstants.DefaultAudioFrameBytes);
                    var rented = ArrayPool<byte>.Shared.Rent(bufferSize);
                    try
                    {
                        var encodedLength = _codec.Encode(frame.Payload.Span, rented.AsSpan(0, bufferSize));
                        if (encodedLength <= 0)
                        {
                            continue;
                        }

                        var seq = unchecked(++_sequenceNumber);
                        var timestampUs = frame.Header.TimestampMicroseconds > 0
                            ? frame.Header.TimestampMicroseconds
                            : GetMonotonicMicroseconds();

                        var header = new MediaFrameHeader(
                            SessionId: _sessionId,
                            StreamId: _streamId,
                            MediaKind: MediaKind.Audio,
                            CodecId: _codec.CodecId,
                            Flags: frame.Header.Flags,
                            SequenceNumber: seq,
                            TimestampMicroseconds: timestampUs);

                        await _mediaTransport.SendFrameAsync(
                            header,
                            rented.AsMemory(0, encodedLength),
                            cancellationToken).ConfigureAwait(false);

                        Interlocked.Increment(ref _sentFramesCount);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception)
                    {
                        // 一時的な UDP 送信エラー時はキャプチャを継続し、マイクのウォーム状態を維持する。
                        Interlocked.Increment(ref _sendErrorCount);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }

                // ソースが正常終了した場合はループも終了する
                break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception)
            {
                try
                {
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private long GetMonotonicMicroseconds()
    {
        var elapsed = Stopwatch.GetElapsedTime(_startTimestamp);
        return elapsed.Ticks / TimeSpan.TicksPerMicrosecond;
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
