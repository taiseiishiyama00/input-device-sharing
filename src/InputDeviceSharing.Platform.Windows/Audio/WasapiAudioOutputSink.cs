using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using InputDeviceSharing.Core.Abstractions;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace InputDeviceSharing.Platform.Windows.Audio;

/// <summary>
/// WASAPI 共有モードによる常時オープン低遅延オーディオ出力シンク（<see cref="IMediaSink"/> 実装）。
/// 1ms 高精度タイマー（timeBeginPeriod）と 30ms プリバッファ付き <see cref="SmoothingWaveProvider"/> に加え、
/// デバイス無効化・PlaybackStopped・DMA 読み出し停止時の自動再オープンにより無音停止を防ぐ。
/// </summary>
public sealed partial class WasapiAudioOutputSink : IMediaSink
{
    private const int OutputLatencyMilliseconds = 20;
    private const int PrebufferMilliseconds = 30;
    private const int BufferDurationMilliseconds = 300;
    private const int MaxBufferedMillisecondsBeforeTrim = 160;
    private static readonly TimeSpan WatchdogPollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan OutputStallTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan RecoveryDebounceDelay = TimeSpan.FromMilliseconds(150);

    private readonly Lock _syncLock = new();
    private readonly Channel<string> _recoverySignalChannel = Channel.CreateBounded<string>(
        new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });

    private MMDevice? _device;
    private WasapiOut? _wasapiOut;
    private SmoothingWaveProvider? _waveProvider;
    private RenderFormatConverter? _converter;
    private EventHandler<StoppedEventArgs>? _playbackStoppedHandler;
    private AudioEndpointNotificationWatcher? _endpointWatcher;
    private CancellationTokenSource? _lifecycleCts;
    private Task? _recoveryLoopTask;

    private string? _requestedDeviceId;
    private string? _activeDeviceId;
    private string? _activeDeviceName;
    private string? _lastError;
    private long _recoveryCount;
    private int _generation;
    private bool _timerPeriodAcquired;
    private bool _opened;
    private bool _disposed;

    public MediaFormat Format => PcmResampler.UnifiedAudioFormat;

    public long RecoveryCount => Interlocked.Read(ref _recoveryCount);

    public bool IsPlaying
    {
        get
        {
            lock (_syncLock)
            {
                return _opened && !_disposed && _wasapiOut is not null;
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

    public Task OpenAsync(string deviceId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_syncLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_opened)
            {
                throw new InvalidOperationException("出力シンクは既にオープンされています。");
            }

            _requestedDeviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId;
            bool timerAcquired = false;

            try
            {
                // Windows 既定の 15.625ms タイマー解像度を 1ms へ引き上げ、10ms プレイアウト周期を正確にする
                timerAcquired = TimeBeginPeriod(1) == 0;
                _timerPeriodAcquired = timerAcquired;

                OpenOutputLocked(_requestedDeviceId);
                _opened = true;

                _lifecycleCts = new CancellationTokenSource();
                var lifecycleToken = _lifecycleCts.Token;

                _endpointWatcher = new AudioEndpointNotificationWatcher(
                    DataFlow.Render,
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
            catch
            {
                if (timerAcquired)
                {
                    _ = TimeEndPeriod(1);
                }

                _timerPeriodAcquired = false;
                throw;
            }
        }

        return Task.CompletedTask;
    }

    public void WriteFrame(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
        {
            return;
        }

        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            if (!_opened)
            {
                throw new InvalidOperationException("出力シンクがオープンされていません。先に OpenAsync を呼び出してください。");
            }

            // デバイス再オープン中の一時的な未接続区間は例外にせずスキップしてプレイアウトループを維持する
            if (_converter is null || _waveProvider is null)
            {
                return;
            }

            int maxBytes = _converter.GetMaxOutputByteCount(payload.Length);
            if (maxBytes == 0)
            {
                return;
            }

            byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
            try
            {
                int written = _converter.Convert(payload, rented.AsSpan(0, maxBytes));
                if (written > 0)
                {
                    _waveProvider.EnqueueAudio(rented, 0, written);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    public void WriteSilence(int frameCount)
    {
        if (frameCount <= 0)
        {
            return;
        }

        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            if (!_opened)
            {
                throw new InvalidOperationException("出力シンクがオープンされていません。先に OpenAsync を呼び出してください。");
            }

            if (_waveProvider is null)
            {
                return;
            }

            // ゲート閉止や無通信時は残留バッファをクリアし、SmoothingWaveProvider から純粋な無音ゼロを即時出力する。
            // これにより無音蓄積による遅延膨張・再開時の音声破棄を完全に防ぐ。
            _waveProvider.ResetToSilence();
        }
    }

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? lifecycleCts;
        Task? recoveryLoopTask;
        AudioEndpointNotificationWatcher? endpointWatcher;
        OutputResources resources;
        bool releaseTimer;

        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _opened = false;
            _generation++;
            lifecycleCts = _lifecycleCts;
            recoveryLoopTask = _recoveryLoopTask;
            endpointWatcher = _endpointWatcher;
            releaseTimer = _timerPeriodAcquired;
            _lifecycleCts = null;
            _recoveryLoopTask = null;
            _endpointWatcher = null;
            _timerPeriodAcquired = false;
            resources = DetachOutputResourcesLocked();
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

        DisposeOutputResources(resources);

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

        if (releaseTimer)
        {
            _ = TimeEndPeriod(1);
        }
    }

    private void OpenOutputLocked(string? deviceId)
    {
        MMDevice? device = null;
        WasapiOut? wasapiOut = null;
        EventHandler<StoppedEventArgs>? stoppedHandler = null;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            device = string.IsNullOrWhiteSpace(deviceId)
                ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                : enumerator.GetDevice(deviceId);

            WaveFormat mixFormat = device.AudioClient.MixFormat;
            var converter = new RenderFormatConverter(
                mixFormat.SampleRate,
                mixFormat.Channels,
                mixFormat.BitsPerSample,
                PcmResampler.IsIeeeFloat(mixFormat));

            var waveProvider = new SmoothingWaveProvider(
                mixFormat,
                prebufferMilliseconds: PrebufferMilliseconds,
                bufferDurationMilliseconds: BufferDurationMilliseconds,
                maxBufferedMillisecondsBeforeTrim: MaxBufferedMillisecondsBeforeTrim);

            wasapiOut = new WasapiOut(
                device,
                AudioClientShareMode.Shared,
                useEventSync: true,
                latency: OutputLatencyMilliseconds);

            int generation = ++_generation;
            stoppedHandler = (_, e) => OnPlaybackStopped(generation, e);
            wasapiOut.PlaybackStopped += stoppedHandler;

            wasapiOut.Init(waveProvider);

            // 切替時の頭切れを防ぐためオープン直後から常時再生を開始する（無音時は自動ゼロ供給）。
            wasapiOut.Play();

            _device = device;
            _wasapiOut = wasapiOut;
            _waveProvider = waveProvider;
            _converter = converter;
            _playbackStoppedHandler = stoppedHandler;
            _activeDeviceId = TryReadDeviceId(device);
            _activeDeviceName = TryReadDeviceFriendlyName(device);
            _lastError = null;
        }
        catch
        {
            if (wasapiOut is not null)
            {
                if (stoppedHandler is not null)
                {
                    wasapiOut.PlaybackStopped -= stoppedHandler;
                }

                wasapiOut.Dispose();
            }

            device?.Dispose();
            _wasapiOut = null;
            _device = null;
            _waveProvider = null;
            _converter = null;
            _playbackStoppedHandler = null;
            _activeDeviceId = null;
            _activeDeviceName = null;
            throw;
        }
    }

    private OutputResources DetachOutputResourcesLocked()
    {
        var resources = new OutputResources(_wasapiOut, _device, _playbackStoppedHandler);
        _wasapiOut = null;
        _device = null;
        _waveProvider = null;
        _converter = null;
        _playbackStoppedHandler = null;
        _activeDeviceId = null;
        _activeDeviceName = null;
        return resources;
    }

    private static void DisposeOutputResources(OutputResources resources)
    {
        if (resources.WasapiOut is not null)
        {
            try
            {
                if (resources.StoppedHandler is not null)
                {
                    resources.WasapiOut.PlaybackStopped -= resources.StoppedHandler;
                }

                resources.WasapiOut.Stop();
            }
            catch
            {
            }
            finally
            {
                try
                {
                    resources.WasapiOut.Dispose();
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
            if (_disposed || !_opened)
            {
                return;
            }
        }

        _recoverySignalChannel.Writer.TryWrite(reason);
    }

    private void OnPlaybackStopped(int generation, StoppedEventArgs e)
    {
        bool shouldRecover = false;
        lock (_syncLock)
        {
            if (generation == _generation && !_disposed)
            {
                _lastError = e.Exception?.Message ?? "再生が予期せず停止しました";
                shouldRecover = true;
            }
        }

        if (shouldRecover)
        {
            RequestRecovery(_lastError ?? "PlaybackStopped");
        }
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

                await Task.Delay(RecoveryDebounceDelay, ct).ConfigureAwait(false);
                while (_recoverySignalChannel.Reader.TryRead(out _))
                {
                }

                bool recovered = TryReopenOutput(ct);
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
        bool isStalledOrStopped = false;
        lock (_syncLock)
        {
            if (_disposed)
            {
                return null;
            }

            needsReopenNow = _wasapiOut is null || _waveProvider is null;
            if (!needsReopenNow)
            {
                bool notPlaying = _wasapiOut!.PlaybackState != PlaybackState.Playing;
                bool readStalled = Stopwatch.GetElapsedTime(_waveProvider!.LastReadTimestampTicks) >= OutputStallTimeout;
                isStalledOrStopped = notPlaying || readStalled;
            }
        }

        if (isStalledOrStopped)
        {
            return "再生停止または DMA 読み出し無応答を検知";
        }

        TimeSpan waitDuration = needsReopenNow
            ? WasapiAudioCaptureSource.ComputeRetryBackoff(consecutiveFailures)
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
            return needsReopenNow ? "出力デバイス復旧リトライ" : null;
        }

        return null;
    }

    private bool TryReopenOutput(CancellationToken ct)
    {
        OutputResources previousResources;
        string? requestedDeviceId;

        lock (_syncLock)
        {
            if (_disposed || ct.IsCancellationRequested)
            {
                return false;
            }

            _generation++;
            requestedDeviceId = _requestedDeviceId;
            previousResources = DetachOutputResourcesLocked();
        }

        DisposeOutputResources(previousResources);

        lock (_syncLock)
        {
            if (_disposed || ct.IsCancellationRequested)
            {
                return false;
            }

            try
            {
                OpenOutputLocked(requestedDeviceId);
                return true;
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                return false;
            }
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

    [LibraryImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static partial uint TimeBeginPeriod(uint uPeriod);

    [LibraryImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static partial uint TimeEndPeriod(uint uPeriod);

    private readonly record struct OutputResources(
        WasapiOut? WasapiOut,
        MMDevice? Device,
        EventHandler<StoppedEventArgs>? StoppedHandler);
}

/// <summary>
/// WASAPI 再生スレッドの DMA 読み出し単位（20ms 等）での部分アンダーランを防ぐプリバッファ付き <see cref="IWaveProvider"/>。
/// 十分な再生クッション（既定 30ms）が溜まってから連続読み出しを開始し、無音時はゼロを直接返す。
/// </summary>
internal sealed class SmoothingWaveProvider : IWaveProvider
{
    private readonly Lock _lock = new();
    private readonly BufferedWaveProvider _buffered;
    private readonly int _prebufferBytes;
    private readonly int _maxBufferedBytes;

    private long _lastReadTimestampTicks = Stopwatch.GetTimestamp();
    private bool _isPlaying;

    public SmoothingWaveProvider(
        WaveFormat waveFormat,
        int prebufferMilliseconds = 30,
        int bufferDurationMilliseconds = 300,
        int maxBufferedMillisecondsBeforeTrim = 160)
    {
        WaveFormat = waveFormat ?? throw new ArgumentNullException(nameof(waveFormat));
        _buffered = new BufferedWaveProvider(waveFormat)
        {
            DiscardOnBufferOverflow = true,
            ReadFully = false,
            BufferDuration = TimeSpan.FromMilliseconds(bufferDurationMilliseconds),
        };

        int bytesPerMs = Math.Max(waveFormat.BlockAlign, waveFormat.AverageBytesPerSecond / 1000);
        _prebufferBytes = AlignToBlock(bytesPerMs * prebufferMilliseconds, waveFormat.BlockAlign);
        _maxBufferedBytes = AlignToBlock(bytesPerMs * maxBufferedMillisecondsBeforeTrim, waveFormat.BlockAlign);
    }

    public WaveFormat WaveFormat { get; }

    public long LastReadTimestampTicks => Interlocked.Read(ref _lastReadTimestampTicks);

    public int BufferedBytes
    {
        get
        {
            lock (_lock)
            {
                return _buffered.BufferedBytes;
            }
        }
    }

    public void EnqueueAudio(byte[] buffer, int offset, int count)
    {
        if (count <= 0)
        {
            return;
        }

        lock (_lock)
        {
            // クロック差等で再生側が遅延膨張した場合は古い滞留分だけ捨てて最新音声を優先する
            if (_buffered.BufferedBytes + count > _maxBufferedBytes)
            {
                int targetBytes = Math.Max(_prebufferBytes, _maxBufferedBytes / 2);
                int bytesToDrop = AlignToBlock(
                    Math.Max(0, (_buffered.BufferedBytes + count) - targetBytes),
                    WaveFormat.BlockAlign);

                if (bytesToDrop > 0 && _buffered.BufferedBytes > 0)
                {
                    int actualDrop = Math.Min(bytesToDrop, _buffered.BufferedBytes);
                    byte[] discard = ArrayPool<byte>.Shared.Rent(actualDrop);
                    try
                    {
                        _ = _buffered.Read(discard, 0, actualDrop);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(discard);
                    }
                }
            }

            _buffered.AddSamples(buffer, offset, count);
        }
    }

    public void ResetToSilence()
    {
        lock (_lock)
        {
            if (_buffered.BufferedBytes > 0)
            {
                _buffered.ClearBuffer();
            }

            _isPlaying = false;
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        Interlocked.Exchange(ref _lastReadTimestampTicks, Stopwatch.GetTimestamp());

        lock (_lock)
        {
            if (!_isPlaying)
            {
                if (_buffered.BufferedBytes < _prebufferBytes)
                {
                    Array.Clear(buffer, offset, count);
                    return count;
                }

                _isPlaying = true;
            }

            int read = _buffered.Read(buffer, offset, count);
            if (read < count)
            {
                Array.Clear(buffer, offset + read, count - read);
                if (_buffered.BufferedBytes == 0)
                {
                    _isPlaying = false;
                }
            }

            return count;
        }
    }

    private static int AlignToBlock(int bytes, int blockAlign)
    {
        if (blockAlign <= 1)
        {
            return bytes;
        }

        return (bytes / blockAlign) * blockAlign;
    }
}
