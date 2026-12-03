using System.Buffers;
using System.Runtime.InteropServices;
using InputDeviceSharing.Core.Abstractions;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace InputDeviceSharing.Platform.Windows.Audio;

/// <summary>
/// WASAPI 共有モードによる常時オープン低遅延オーディオ出力シンク（<see cref="IMediaSink"/> 実装）。
/// 1ms 高精度タイマー（timeBeginPeriod）と 30ms プリバッファ付き <see cref="SmoothingWaveProvider"/> により、
/// WASAPI DMA 読み出しチャンク境界での無音アンダーラン・ロボット声化を完全に防止する。
/// </summary>
public sealed partial class WasapiAudioOutputSink : IMediaSink
{
    private const int OutputLatencyMilliseconds = 20;
    private const int PrebufferMilliseconds = 30;
    private const int BufferDurationMilliseconds = 300;
    private const int MaxBufferedMillisecondsBeforeTrim = 160;

    private readonly Lock _syncLock = new();

    private MMDevice? _device;
    private WasapiOut? _wasapiOut;
    private SmoothingWaveProvider? _waveProvider;
    private RenderFormatConverter? _converter;
    private bool _timerPeriodAcquired;
    private bool _opened;
    private bool _disposed;

    public MediaFormat Format => PcmResampler.UnifiedAudioFormat;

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

            MMDevice? device = null;
            WasapiOut? wasapiOut = null;
            bool timerAcquired = false;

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

                // Windows 既定の 15.625ms タイマー解像度を 1ms へ引き上げ、10ms プレイアウト周期を正確にする
                timerAcquired = TimeBeginPeriod(1) == 0;

                wasapiOut = new WasapiOut(
                    device,
                    AudioClientShareMode.Shared,
                    useEventSync: true,
                    latency: OutputLatencyMilliseconds);
                wasapiOut.Init(waveProvider);

                // 切替時の頭切れを防ぐためオープン直後から常時再生を開始する（無音時は自動ゼロ供給）。
                wasapiOut.Play();

                _device = device;
                _wasapiOut = wasapiOut;
                _waveProvider = waveProvider;
                _converter = converter;
                _timerPeriodAcquired = timerAcquired;
                _opened = true;
            }
            catch
            {
                if (timerAcquired)
                {
                    _ = TimeEndPeriod(1);
                }

                wasapiOut?.Dispose();
                device?.Dispose();
                _wasapiOut = null;
                _device = null;
                _waveProvider = null;
                _converter = null;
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

            if (!_opened || _converter is null || _waveProvider is null)
            {
                throw new InvalidOperationException("出力シンクがオープンされていません。先に OpenAsync を呼び出してください。");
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

            if (!_opened || _waveProvider is null)
            {
                throw new InvalidOperationException("出力シンクがオープンされていません。先に OpenAsync を呼び出してください。");
            }

            // ゲート閉止や無通信時は残留バッファをクリアし、SmoothingWaveProvider から純粋な無音ゼロを即時出力する。
            // これにより無音蓄積による遅延膨張・再開時の音声破棄を完全に防ぐ。
            _waveProvider.ResetToSilence();
        }
    }

    public ValueTask DisposeAsync()
    {
        WasapiOut? wasapiOut;
        MMDevice? device;
        bool releaseTimer;

        lock (_syncLock)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            _opened = false;
            wasapiOut = _wasapiOut;
            device = _device;
            releaseTimer = _timerPeriodAcquired;
            _wasapiOut = null;
            _device = null;
            _waveProvider = null;
            _converter = null;
            _timerPeriodAcquired = false;
        }

        if (wasapiOut is not null)
        {
            try
            {
                wasapiOut.Stop();
            }
            catch
            {
            }
            finally
            {
                wasapiOut.Dispose();
            }
        }

        device?.Dispose();

        if (releaseTimer)
        {
            _ = TimeEndPeriod(1);
        }

        return ValueTask.CompletedTask;
    }

    [LibraryImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static partial uint TimeBeginPeriod(uint uPeriod);

    [LibraryImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static partial uint TimeEndPeriod(uint uPeriod);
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
