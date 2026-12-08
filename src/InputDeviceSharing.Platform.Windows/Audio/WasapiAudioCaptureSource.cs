using System.Diagnostics;
using System.Threading.Channels;
using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Protocol;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace InputDeviceSharing.Platform.Windows.Audio;

/// <summary>
/// WASAPI 共有モードによる低遅延マイクキャプチャソース（<see cref="IMediaSource"/> 実装）。
/// デバイス瞬断・既定マイク変更・WASAPI キャプチャ停止／無応答を検知した際は、
/// ストリームを閉じずにバックグラウンドで自動再オープンして送信を継続する。
/// </summary>
public sealed class WasapiAudioCaptureSource : IMediaSource
{
    private const int CaptureBufferMilliseconds = 10;
    private const int ChannelCapacity = 16;
    private static readonly TimeSpan WatchdogPollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CaptureStallTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan RecoveryDebounceDelay = TimeSpan.FromMilliseconds(150);

    private readonly uint _sessionId;
    private readonly byte _streamId;
    private readonly Lock _syncLock = new();
    private readonly Channel<MediaFrame> _frameChannel;
    private readonly Channel<string> _recoverySignalChannel;

    private MMDevice? _device;
    private WasapiCapture? _capture;
    private CaptureFrameAccumulator? _accumulator;
    private TaskCompletionSource? _recordingStoppedTcs;
    private EventHandler<WaveInEventArgs>? _dataAvailableHandler;
    private EventHandler<StoppedEventArgs>? _recordingStoppedHandler;
    private AudioEndpointNotificationWatcher? _endpointWatcher;
    private CancellationTokenSource? _lifecycleCts;
    private Task? _recoveryLoopTask;

    private string? _requestedDeviceId;
    private string? _activeDeviceId;
    private string? _activeDeviceName;
    private string? _lastError;
    private long _startTimestampTicks;
    private long _lastDataTimestampTicks;
    private long _recoveryCount;
    private uint _nextSequenceNumber;
    private int _generation;
    private bool _started;
    private bool _disposed;

    public WasapiAudioCaptureSource(uint sessionId = 0, byte streamId = 1)
    {
        _sessionId = sessionId;
        _streamId = streamId;
        _frameChannel = Channel.CreateBounded<MediaFrame>(new BoundedChannelOptions(ChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = false,
            SingleWriter = false,
        });
        _recoverySignalChannel = Channel.CreateBounded<string>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
    }

    public MediaFormat Format => PcmResampler.UnifiedAudioFormat;

    public long RecoveryCount => Interlocked.Read(ref _recoveryCount);

    public bool IsCapturing
    {
        get
        {
            lock (_syncLock)
            {
                return _started && !_disposed && _capture is not null;
            }
        }
    }

    public string? ActiveDeviceName
    {
        get
        {
            lock (_syncLock)
            {
                return _activeDeviceName;
            }
        }
    }

    public string? LastError
    {
        get
        {
            lock (_syncLock)
            {
                return _lastError;
            }
        }
    }

    public Task StartAsync(string? deviceId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_syncLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_started)
            {
                throw new InvalidOperationException("キャプチャは既に開始されています。");
            }

            _requestedDeviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId;
            _startTimestampTicks = Stopwatch.GetTimestamp();
            _nextSequenceNumber = 0;

            OpenCaptureLocked(_requestedDeviceId);

            _started = true;
            _lifecycleCts = new CancellationTokenSource();
            var lifecycleToken = _lifecycleCts.Token;

            _endpointWatcher = new AudioEndpointNotificationWatcher(
                DataFlow.Capture,
                getTargetDeviceId: () => _requestedDeviceId,
                getActiveDeviceId: () =>
                {
                    lock (_syncLock)
                    {
                        return _activeDeviceId;
                    }
                },
                onRelevantChange: RequestRecovery);

            _recoveryLoopTask = Task.Run(() => RunWatchdogAndRecoveryLoopAsync(lifecycleToken), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    public IAsyncEnumerable<MediaFrame> ReadFramesAsync(CancellationToken cancellationToken)
    {
        return _frameChannel.Reader.ReadAllAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? lifecycleCts;
        Task? recoveryLoopTask;
        AudioEndpointNotificationWatcher? endpointWatcher;
        CaptureResources resources;

        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _generation++;
            lifecycleCts = _lifecycleCts;
            recoveryLoopTask = _recoveryLoopTask;
            endpointWatcher = _endpointWatcher;
            _lifecycleCts = null;
            _recoveryLoopTask = null;
            _endpointWatcher = null;
            resources = DetachCaptureResourcesLocked();
        }

        endpointWatcher?.Dispose();
        _recoverySignalChannel.Writer.TryComplete();

        if (lifecycleCts is not null)
        {
            try
            {
                await lifecycleCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        await DisposeCaptureResourcesAsync(resources).ConfigureAwait(false);

        if (recoveryLoopTask is not null)
        {
            try
            {
                await recoveryLoopTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        lifecycleCts?.Dispose();
        _frameChannel.Writer.TryComplete();
    }

    private void OpenCaptureLocked(string? deviceId)
    {
        MMDevice? device = null;
        WasapiCapture? capture = null;
        EventHandler<WaveInEventArgs>? dataHandler = null;
        EventHandler<StoppedEventArgs>? stoppedHandler = null;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            device = string.IsNullOrWhiteSpace(deviceId)
                ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia)
                : enumerator.GetDevice(deviceId);

            capture = new WasapiCapture(device, useEventSync: true, audioBufferMillisecondsLength: CaptureBufferMilliseconds);
            WaveFormat waveFormat = capture.WaveFormat;
            var accumulator = new CaptureFrameAccumulator(
                waveFormat.SampleRate,
                waveFormat.Channels,
                waveFormat.BitsPerSample,
                PcmResampler.IsIeeeFloat(waveFormat));

            int generation = ++_generation;
            var stoppedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dataHandler = (_, e) => OnDataAvailable(generation, e);
            stoppedHandler = (_, e) => OnRecordingStopped(generation, stoppedTcs, e);

            _device = device;
            _capture = capture;
            _accumulator = accumulator;
            _recordingStoppedTcs = stoppedTcs;
            _dataAvailableHandler = dataHandler;
            _recordingStoppedHandler = stoppedHandler;
            _activeDeviceId = TryReadDeviceId(device);
            _activeDeviceName = TryReadDeviceFriendlyName(device);
            _lastError = null;
            Interlocked.Exchange(ref _lastDataTimestampTicks, Stopwatch.GetTimestamp());

            capture.DataAvailable += dataHandler;
            capture.RecordingStopped += stoppedHandler;

            capture.StartRecording();
        }
        catch
        {
            if (capture is not null)
            {
                if (dataHandler is not null)
                {
                    capture.DataAvailable -= dataHandler;
                }

                if (stoppedHandler is not null)
                {
                    capture.RecordingStopped -= stoppedHandler;
                }

                capture.Dispose();
            }

            device?.Dispose();
            _capture = null;
            _device = null;
            _accumulator = null;
            _recordingStoppedTcs = null;
            _dataAvailableHandler = null;
            _recordingStoppedHandler = null;
            _activeDeviceId = null;
            _activeDeviceName = null;
            throw;
        }
    }

    private CaptureResources DetachCaptureResourcesLocked()
    {
        var resources = new CaptureResources(
            _capture,
            _device,
            _recordingStoppedTcs,
            _dataAvailableHandler,
            _recordingStoppedHandler);

        _capture = null;
        _device = null;
        _accumulator = null;
        _recordingStoppedTcs = null;
        _dataAvailableHandler = null;
        _recordingStoppedHandler = null;
        _activeDeviceId = null;
        _activeDeviceName = null;

        return resources;
    }

    private static async Task DisposeCaptureResourcesAsync(CaptureResources resources)
    {
        if (resources.Capture is not null)
        {
            try
            {
                resources.Capture.StopRecording();

                if (resources.StoppedTcs is not null)
                {
                    await Task.WhenAny(resources.StoppedTcs.Task, Task.Delay(500)).ConfigureAwait(false);
                }
            }
            catch
            {
                // デバイス抜去時など停止例外は破棄処理で握りつぶしてリークを防ぐ。
            }
            finally
            {
                if (resources.DataHandler is not null)
                {
                    resources.Capture.DataAvailable -= resources.DataHandler;
                }

                if (resources.StoppedHandler is not null)
                {
                    resources.Capture.RecordingStopped -= resources.StoppedHandler;
                }

                try
                {
                    resources.Capture.Dispose();
                }
                catch
                {
                }
            }
        }

        try
        {
            resources.Device?.Dispose();
        }
        catch
        {
        }
    }

    private void RequestRecovery(string reason)
    {
        lock (_syncLock)
        {
            if (_disposed || !_started)
            {
                return;
            }
        }

        _recoverySignalChannel.Writer.TryWrite(reason);
    }

    private async Task RunWatchdogAndRecoveryLoopAsync(CancellationToken ct)
    {
        int consecutiveFailures = 0;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                string? triggerReason = await WaitForRecoveryTriggerOrPollAsync(consecutiveFailures, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                if (triggerReason is null)
                {
                    continue;
                }

                // デバイス切替時の連続通知を 1 回の再オープンへまとめる
                await Task.Delay(RecoveryDebounceDelay, ct).ConfigureAwait(false);
                while (_recoverySignalChannel.Reader.TryRead(out _))
                {
                }

                bool recovered = await TryReopenCaptureAsync(ct).ConfigureAwait(false);
                if (recovered)
                {
                    consecutiveFailures = 0;
                    Interlocked.Increment(ref _recoveryCount);
                }
                else
                {
                    consecutiveFailures++;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                consecutiveFailures++;
            }
        }
    }

    private async Task<string?> WaitForRecoveryTriggerOrPollAsync(int consecutiveFailures, CancellationToken ct)
    {
        if (_recoverySignalChannel.Reader.TryRead(out string? pendingReason))
        {
            return pendingReason;
        }

        bool needsReopenNow;
        bool isStalled = false;
        lock (_syncLock)
        {
            if (_disposed)
            {
                return null;
            }

            needsReopenNow = _capture is null;
            if (!needsReopenNow)
            {
                long lastTicks = Interlocked.Read(ref _lastDataTimestampTicks);
                isStalled = Stopwatch.GetElapsedTime(lastTicks) >= CaptureStallTimeout;
            }
        }

        if (isStalled)
        {
            return "キャプチャ無応答を検知";
        }

        TimeSpan waitDuration = needsReopenNow
            ? ComputeRetryBackoff(consecutiveFailures)
            : WatchdogPollInterval;

        using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        pollCts.CancelAfter(waitDuration);
        try
        {
            if (await _recoverySignalChannel.Reader.WaitToReadAsync(pollCts.Token).ConfigureAwait(false) &&
                _recoverySignalChannel.Reader.TryRead(out string? signaledReason))
            {
                return signaledReason;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return needsReopenNow ? "デバイス復旧リトライ" : null;
        }

        return null;
    }

    private async Task<bool> TryReopenCaptureAsync(CancellationToken ct)
    {
        CaptureResources previousResources;
        string? requestedDeviceId;

        lock (_syncLock)
        {
            if (_disposed || ct.IsCancellationRequested)
            {
                return false;
            }

            _generation++;
            requestedDeviceId = _requestedDeviceId;
            previousResources = DetachCaptureResourcesLocked();
        }

        await DisposeCaptureResourcesAsync(previousResources).ConfigureAwait(false);

        lock (_syncLock)
        {
            if (_disposed || ct.IsCancellationRequested)
            {
                return false;
            }

            try
            {
                OpenCaptureLocked(requestedDeviceId);
                return true;
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                return false;
            }
        }
    }

    internal static TimeSpan ComputeRetryBackoff(int consecutiveFailures)
    {
        int clamped = Math.Clamp(consecutiveFailures, 0, 3);
        int delayMs = clamped switch
        {
            0 => 500,
            1 => 1000,
            2 => 2000,
            _ => 3000,
        };
        return TimeSpan.FromMilliseconds(delayMs);
    }

    private void OnDataAvailable(int generation, WaveInEventArgs e)
    {
        CaptureFrameAccumulator? accumulator;
        lock (_syncLock)
        {
            if (_disposed || generation != _generation || _accumulator is null)
            {
                return;
            }

            Interlocked.Exchange(ref _lastDataTimestampTicks, Stopwatch.GetTimestamp());
            if (e.BytesRecorded <= 0)
            {
                return;
            }

            accumulator = _accumulator;
        }

        ReadOnlySpan<byte> capturedSpan = e.Buffer.AsSpan(0, e.BytesRecorded);
        accumulator.Process(capturedSpan, EmitFrame);
    }

    private void EmitFrame(byte[] framePayload)
    {
        long elapsedTicks = Stopwatch.GetTimestamp() - _startTimestampTicks;
        long timestampMicroseconds = (long)(elapsedTicks * 1_000_000.0 / Stopwatch.Frequency);
        uint seq = _nextSequenceNumber++;

        var header = new MediaFrameHeader(
            _sessionId,
            _streamId,
            MediaKind.Audio,
            CodecId.PcmS16Le,
            Flags: 0,
            seq,
            timestampMicroseconds);

        var frame = new MediaFrame(header, framePayload);
        _frameChannel.Writer.TryWrite(frame);
    }

    private void OnRecordingStopped(int generation, TaskCompletionSource stoppedTcs, StoppedEventArgs e)
    {
        stoppedTcs.TrySetResult();

        bool shouldRecover = false;
        lock (_syncLock)
        {
            if (generation == _generation && !_disposed)
            {
                _lastError = e.Exception?.Message ?? "キャプチャが予期せず停止しました";
                shouldRecover = true;
            }
        }

        if (shouldRecover)
        {
            // ストリームチャネルは閉じず、バックグラウンドで自動再オープンして送信を継続する
            RequestRecovery(_lastError ?? "RecordingStopped");
        }
    }

    private static string? TryReadDeviceId(MMDevice device)
    {
        try
        {
            return device.ID;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadDeviceFriendlyName(MMDevice device)
    {
        try
        {
            return device.FriendlyName;
        }
        catch
        {
            return null;
        }
    }

    private readonly record struct CaptureResources(
        WasapiCapture? Capture,
        MMDevice? Device,
        TaskCompletionSource? StoppedTcs,
        EventHandler<WaveInEventArgs>? DataHandler,
        EventHandler<StoppedEventArgs>? StoppedHandler);
}
