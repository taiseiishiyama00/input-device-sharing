using System.Buffers;
using InputDeviceSharing.Core.Abstractions;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace InputDeviceSharing.Platform.Windows.Audio;

/// <summary>
/// WASAPI 共有モードによる常時オープン低遅延オーディオ出力シンク（<see cref="IMediaSink"/> 実装）。
/// VB-Cable 等の仮想デバイスを常時再生状態に保ち、非アクティブ時は無音 PCM を供給する。
/// </summary>
public sealed class WasapiAudioOutputSink : IMediaSink
{
    private const int OutputLatencyMilliseconds = 20;
    private const int BufferDurationMilliseconds = 120;

    private readonly Lock _syncLock = new();

    private MMDevice? _device;
    private WasapiOut? _wasapiOut;
    private BufferedWaveProvider? _bufferedProvider;
    private RenderFormatConverter? _converter;
    private byte[]? _zeroChunk;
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

                var bufferedProvider = new BufferedWaveProvider(mixFormat)
                {
                    DiscardOnBufferOverflow = true,
                    ReadFully = true,
                    BufferDuration = TimeSpan.FromMilliseconds(BufferDurationMilliseconds),
                };

                wasapiOut = new WasapiOut(
                    device,
                    AudioClientShareMode.Shared,
                    useEventSync: true,
                    latency: OutputLatencyMilliseconds);
                wasapiOut.Init(bufferedProvider);

                int silenceChunkBytes = Math.Max(converter.GetSilenceByteCount(1), converter.BytesPerTargetFrame);
                _zeroChunk = new byte[silenceChunkBytes];

                // 切替時の頭切れを防ぐためオープン直後から常時再生を開始する。
                wasapiOut.Play();

                _device = device;
                _wasapiOut = wasapiOut;
                _bufferedProvider = bufferedProvider;
                _converter = converter;
                _opened = true;
            }
            catch
            {
                wasapiOut?.Dispose();
                device?.Dispose();
                _wasapiOut = null;
                _device = null;
                _bufferedProvider = null;
                _converter = null;
                _zeroChunk = null;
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

            if (!_opened || _converter is null || _bufferedProvider is null)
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
                    _bufferedProvider.AddSamples(rented, 0, written);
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

            if (!_opened || _converter is null || _bufferedProvider is null || _zeroChunk is null)
            {
                throw new InvalidOperationException("出力シンクがオープンされていません。先に OpenAsync を呼び出してください。");
            }

            int remaining = _converter.GetSilenceByteCount(frameCount);
            while (remaining > 0)
            {
                int chunk = Math.Min(remaining, _zeroChunk.Length);
                _bufferedProvider.AddSamples(_zeroChunk, 0, chunk);
                remaining -= chunk;
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        WasapiOut? wasapiOut;
        MMDevice? device;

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
            _wasapiOut = null;
            _device = null;
            _bufferedProvider = null;
            _converter = null;
            _zeroChunk = null;
        }

        if (wasapiOut is not null)
        {
            try
            {
                wasapiOut.Stop();
            }
            catch
            {
                // 破棄時のデバイス状態変化による例外は無視してリソースを確実に解放する。
            }
            finally
            {
                wasapiOut.Dispose();
            }
        }

        device?.Dispose();
        return ValueTask.CompletedTask;
    }
}
