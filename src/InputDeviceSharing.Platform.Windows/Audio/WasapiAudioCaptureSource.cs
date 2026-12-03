using System.Diagnostics;
using System.Threading.Channels;
using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Protocol;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace InputDeviceSharing.Platform.Windows.Audio;

/// <summary>
/// WASAPI 共有モードによる低遅延マイクキャプチャソース（<see cref="IMediaSource"/> 実装）。
/// </summary>
public sealed class WasapiAudioCaptureSource : IMediaSource
{
    private const int CaptureBufferMilliseconds = 10;
    private const int ChannelCapacity = 16;

    private readonly uint _sessionId;
    private readonly byte _streamId;
    private readonly Lock _syncLock = new();
    private readonly Channel<MediaFrame> _frameChannel;

    private MMDevice? _device;
    private WasapiCapture? _capture;
    private CaptureFrameAccumulator? _accumulator;
    private TaskCompletionSource? _recordingStoppedTcs;
    private long _startTimestampTicks;
    private uint _nextSequenceNumber;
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
    }

    public MediaFormat Format => PcmResampler.UnifiedAudioFormat;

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

            MMDevice? device = null;
            WasapiCapture? capture = null;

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

                _device = device;
                _capture = capture;
                _accumulator = accumulator;
                _recordingStoppedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _startTimestampTicks = Stopwatch.GetTimestamp();
                _nextSequenceNumber = 0;

                capture.DataAvailable += OnDataAvailable;
                capture.RecordingStopped += OnRecordingStopped;

                capture.StartRecording();
                _started = true;
            }
            catch
            {
                if (capture is not null)
                {
                    capture.DataAvailable -= OnDataAvailable;
                    capture.RecordingStopped -= OnRecordingStopped;
                    capture.Dispose();
                }

                device?.Dispose();
                _capture = null;
                _device = null;
                _accumulator = null;
                _recordingStoppedTcs = null;
                throw;
            }
        }

        return Task.CompletedTask;
    }

    public IAsyncEnumerable<MediaFrame> ReadFramesAsync(CancellationToken cancellationToken)
    {
        return _frameChannel.Reader.ReadAllAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        WasapiCapture? capture;
        MMDevice? device;
        TaskCompletionSource? stoppedTcs;

        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            capture = _capture;
            device = _device;
            stoppedTcs = _recordingStoppedTcs;
            _capture = null;
            _device = null;
            _accumulator = null;
            _recordingStoppedTcs = null;
        }

        if (capture is not null)
        {
            try
            {
                capture.StopRecording();

                if (stoppedTcs is not null)
                {
                    await Task.WhenAny(stoppedTcs.Task, Task.Delay(500)).ConfigureAwait(false);
                }
            }
            catch
            {
                // デバイス抜去時など停止例外は破棄処理で握りつぶしてリークを防ぐ。
            }
            finally
            {
                capture.DataAvailable -= OnDataAvailable;
                capture.RecordingStopped -= OnRecordingStopped;
                capture.Dispose();
            }
        }

        device?.Dispose();
        _frameChannel.Writer.TryComplete();
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0)
        {
            return;
        }

        CaptureFrameAccumulator? accumulator;
        lock (_syncLock)
        {
            if (_disposed || _accumulator is null)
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

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        _recordingStoppedTcs?.TrySetResult();

        bool isDisposed;
        lock (_syncLock)
        {
            isDisposed = _disposed;
        }

        if (!isDisposed && e.Exception is not null)
        {
            _frameChannel.Writer.TryComplete(e.Exception);
        }
        else
        {
            _frameChannel.Writer.TryComplete();
        }
    }
}
