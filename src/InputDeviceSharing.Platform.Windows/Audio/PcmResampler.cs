using System.Buffers;
using System.Buffers.Binary;
using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Protocol;
using NAudio.Wave;

namespace InputDeviceSharing.Platform.Windows.Audio;

/// <summary>
/// 内部統一音声フォーマット定義および WASAPI フォーマット判定ヘルパー。
/// </summary>
public static class PcmResampler
{
    // KSDATAFORMAT_SUBTYPE_IEEE_FLOAT: 00000003-0000-0010-8000-00aa00389b71
    private static readonly Guid IeeeFloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");

    /// <summary>
    /// v1 内部統一音声フォーマット（48 kHz / 16-bit Signed PCM / Mono）。
    /// </summary>
    public static MediaFormat UnifiedAudioFormat { get; } = new(
        MediaKind.Audio,
        CodecId.PcmS16Le,
        ProtocolConstants.DefaultAudioSampleRate,
        ProtocolConstants.DefaultAudioChannels,
        ProtocolConstants.DefaultAudioBitsPerSample);

    /// <summary>
    /// <see cref="WaveFormat"/> が IEEE 浮動小数点形式（Extensible 含む）かを判定する。
    /// </summary>
    public static bool IsIeeeFloat(WaveFormat waveFormat)
    {
        ArgumentNullException.ThrowIfNull(waveFormat);

        if (waveFormat.Encoding == WaveFormatEncoding.IeeeFloat)
        {
            return true;
        }

        if (waveFormat is WaveFormatExtensible extensible)
        {
            return extensible.SubFormat == IeeeFloatSubFormat;
        }

        return false;
    }

    internal static void ValidateFormat(int sampleRate, int channels, int bitsPerSample, bool isIeeeFloat)
    {
        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "サンプルレートは正の値である必要があります。");
        }

        if (channels <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "チャンネル数は正の値である必要があります。");
        }

        if (isIeeeFloat)
        {
            if (bitsPerSample != 32)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(bitsPerSample),
                    bitsPerSample,
                    "IEEE Float 形式は 32-bit のみ対応しています。");
            }
        }
        else if (bitsPerSample is not (16 or 24 or 32))
        {
            throw new ArgumentOutOfRangeException(
                nameof(bitsPerSample),
                bitsPerSample,
                "整数 PCM 形式は 16-bit / 24-bit / 32-bit のみ対応しています。");
        }
    }

    internal static float ReadSampleAsFloat(ReadOnlySpan<byte> source, int bitsPerSample, bool isIeeeFloat)
    {
        if (isIeeeFloat)
        {
            return BinaryPrimitives.ReadSingleLittleEndian(source);
        }

        return bitsPerSample switch
        {
            16 => Int16ToFloat(BinaryPrimitives.ReadInt16LittleEndian(source)),
            24 => ReadInt24AsFloat(source),
            32 => ReadInt32AsFloat(source),
            _ => throw new NotSupportedException($"未対応の PCM ビット深度です: {bitsPerSample}"),
        };
    }

    internal static void WriteSampleFromFloat(Span<byte> destination, float sample, int bitsPerSample, bool isIeeeFloat)
    {
        float clamped = float.IsNaN(sample) ? 0.0f : Math.Clamp(sample, -1.0f, 1.0f);

        if (isIeeeFloat)
        {
            BinaryPrimitives.WriteSingleLittleEndian(destination, clamped);
            return;
        }

        switch (bitsPerSample)
        {
            case 16:
                BinaryPrimitives.WriteInt16LittleEndian(destination, FloatToInt16(clamped));
                break;
            case 24:
                WriteInt24FromFloat(destination, clamped);
                break;
            case 32:
                WriteInt32FromFloat(destination, clamped);
                break;
            default:
                throw new NotSupportedException($"未対応の PCM ビット深度です: {bitsPerSample}");
        }
    }

    internal static short FloatToInt16(float sample)
    {
        if (float.IsNaN(sample))
        {
            return 0;
        }

        float clamped = Math.Clamp(sample, -1.0f, 1.0f);
        if (clamped >= 1.0f)
        {
            return short.MaxValue;
        }

        if (clamped <= -1.0f)
        {
            return short.MinValue;
        }

        return (short)Math.Round(clamped * 32767.0f, MidpointRounding.AwayFromZero);
    }

    internal static float Int16ToFloat(short sample)
    {
        return sample < 0 ? sample / 32768.0f : sample / 32767.0f;
    }

    private static float ReadInt24AsFloat(ReadOnlySpan<byte> source)
    {
        int value = source[0] | (source[1] << 8) | ((sbyte)source[2] << 16);
        return value < 0 ? value / 8388608.0f : value / 8388607.0f;
    }

    private static void WriteInt24FromFloat(Span<byte> destination, float clamped)
    {
        int value = clamped >= 1.0f
            ? 8388607
            : clamped <= -1.0f
                ? -8388608
                : (int)Math.Round(clamped * 8388607.0f, MidpointRounding.AwayFromZero);

        destination[0] = (byte)(value & 0xFF);
        destination[1] = (byte)((value >> 8) & 0xFF);
        destination[2] = (byte)((value >> 16) & 0xFF);
    }

    private static float ReadInt32AsFloat(ReadOnlySpan<byte> source)
    {
        int value = BinaryPrimitives.ReadInt32LittleEndian(source);
        return value < 0 ? (float)(value / 2147483648.0) : (float)(value / 2147483647.0);
    }

    private static void WriteInt32FromFloat(Span<byte> destination, float clamped)
    {
        int value = clamped >= 1.0f
            ? int.MaxValue
            : clamped <= -1.0f
                ? int.MinValue
                : (int)Math.Round(clamped * 2147483647.0, MidpointRounding.AwayFromZero);

        BinaryPrimitives.WriteInt32LittleEndian(destination, value);
    }
}

/// <summary>
/// 任意の WASAPI キャプチャ入力を 48 kHz / 16-bit Signed PCM / Mono に変換し、
/// 正確な 10 ms（480 サンプル = 960 バイト）フレーム単位で出力するアキュムレータ。
/// </summary>
public sealed class CaptureFrameAccumulator
{
    private const int TargetSampleRate = ProtocolConstants.DefaultAudioSampleRate;
    private const int FrameSamples = ProtocolConstants.DefaultAudioFrameSamples;
    private const int FrameBytes = ProtocolConstants.DefaultAudioFrameBytes;

    private readonly int _bytesPerSample;
    private readonly int _bytesPerSourceFrame;
    private readonly double _resampleStep;
    private readonly byte[] _partialInputBytes;
    private readonly byte[] _outputFrameBuffer = new byte[FrameBytes];

    private int _partialInputByteCount;
    private int _outputSampleCount;
    private double _phase;
    private float _previousSample;
    private bool _hasPreviousSample;

    public CaptureFrameAccumulator(int sampleRate, int channels, int bitsPerSample, bool isIeeeFloat)
    {
        PcmResampler.ValidateFormat(sampleRate, channels, bitsPerSample, isIeeeFloat);

        SourceSampleRate = sampleRate;
        SourceChannels = channels;
        SourceBitsPerSample = bitsPerSample;
        SourceIsIeeeFloat = isIeeeFloat;

        _bytesPerSample = bitsPerSample / 8;
        _bytesPerSourceFrame = channels * _bytesPerSample;
        _resampleStep = (double)sampleRate / TargetSampleRate;
        _partialInputBytes = new byte[_bytesPerSourceFrame];
    }

    public int SourceSampleRate { get; }
    public int SourceChannels { get; }
    public int SourceBitsPerSample { get; }
    public bool SourceIsIeeeFloat { get; }
    public int BufferedSampleCount => _outputSampleCount;

    /// <summary>
    /// 入力バイト列を変換・蓄積し、完成した 960 バイトフレームごとにコールバックを呼び出す。
    /// </summary>
    public void Process(ReadOnlySpan<byte> input, Action<byte[]> onFrameReady)
    {
        ArgumentNullException.ThrowIfNull(onFrameReady);

        if (input.IsEmpty)
        {
            return;
        }

        int offset = 0;

        // 前回の端数バイトと結合して先頭 1 フレームを復元する。
        if (_partialInputByteCount > 0)
        {
            int needed = _bytesPerSourceFrame - _partialInputByteCount;
            int toCopy = Math.Min(needed, input.Length);
            input.Slice(0, toCopy).CopyTo(_partialInputBytes.AsSpan(_partialInputByteCount));
            _partialInputByteCount += toCopy;
            offset += toCopy;

            if (_partialInputByteCount < _bytesPerSourceFrame)
            {
                return;
            }

            ProcessAlignedFrames(_partialInputBytes.AsSpan(0, _bytesPerSourceFrame), onFrameReady);
            _partialInputByteCount = 0;
        }

        int remaining = input.Length - offset;
        int alignedBytes = (remaining / _bytesPerSourceFrame) * _bytesPerSourceFrame;

        if (alignedBytes > 0)
        {
            ProcessAlignedFrames(input.Slice(offset, alignedBytes), onFrameReady);
            offset += alignedBytes;
        }

        int trailing = input.Length - offset;
        if (trailing > 0)
        {
            input.Slice(offset, trailing).CopyTo(_partialInputBytes);
            _partialInputByteCount = trailing;
        }
    }

    /// <summary>
    /// 入力バイト列を変換・蓄積し、完成した 960 バイトフレーム一覧を返す。
    /// </summary>
    public IReadOnlyList<byte[]> Process(ReadOnlySpan<byte> input)
    {
        var frames = new List<byte[]>();
        Process(input, frames.Add);
        return frames;
    }

    /// <summary>
    /// 内部バッファおよびリサンプリング位相を初期化する。
    /// </summary>
    public void Reset()
    {
        _partialInputByteCount = 0;
        _outputSampleCount = 0;
        _phase = 0.0;
        _previousSample = 0.0f;
        _hasPreviousSample = false;
    }

    private void ProcessAlignedFrames(ReadOnlySpan<byte> alignedInput, Action<byte[]> onFrameReady)
    {
        int sourceFrameCount = alignedInput.Length / _bytesPerSourceFrame;
        if (sourceFrameCount == 0)
        {
            return;
        }

        // 高速パス: 48 kHz / 16-bit PCM / Mono の場合はリサンプリングせずそのままフレーム化する。
        if (SourceSampleRate == TargetSampleRate
            && SourceChannels == 1
            && !SourceIsIeeeFloat
            && SourceBitsPerSample == 16)
        {
            for (int i = 0; i < sourceFrameCount; i++)
            {
                short sample = BinaryPrimitives.ReadInt16LittleEndian(alignedInput.Slice(i * 2, 2));
                EmitOutputSample(sample, onFrameReady);
            }

            return;
        }

        // 高速パス: 48 kHz の場合はダウンミックスと量子化のみ（補間なし、遅延ゼロ）。
        if (SourceSampleRate == TargetSampleRate)
        {
            for (int i = 0; i < sourceFrameCount; i++)
            {
                float mono = DownmixFrame(alignedInput.Slice(i * _bytesPerSourceFrame, _bytesPerSourceFrame));
                EmitOutputSample(PcmResampler.FloatToInt16(mono), onFrameReady);
            }

            return;
        }

        // リサンプリングパス: ArrayPool で一時モノラルバッファを確保し線形補間する。
        float[] monoBuffer = ArrayPool<float>.Shared.Rent(sourceFrameCount);
        try
        {
            for (int i = 0; i < sourceFrameCount; i++)
            {
                monoBuffer[i] = DownmixFrame(alignedInput.Slice(i * _bytesPerSourceFrame, _bytesPerSourceFrame));
            }

            ResampleLinear(monoBuffer.AsSpan(0, sourceFrameCount), onFrameReady);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(monoBuffer);
        }
    }

    private void ResampleLinear(ReadOnlySpan<float> monoSamples, Action<byte[]> onFrameReady)
    {
        int count = monoSamples.Length;
        if (count == 0)
        {
            return;
        }

        if (!_hasPreviousSample)
        {
            // 初回チャンクでは index 0 から開始し、index count-1 までは連続補間する。
            while (_phase < count - 1)
            {
                int idx = (int)Math.Floor(_phase);
                double frac = _phase - idx;
                float s0 = monoSamples[idx];
                float s1 = monoSamples[idx + 1];
                float interpolated = (float)(s0 + ((s1 - s0) * frac));
                EmitOutputSample(PcmResampler.FloatToInt16(interpolated), onFrameReady);
                _phase += _resampleStep;
            }

            _previousSample = monoSamples[count - 1];
            _hasPreviousSample = true;
            _phase -= count;
            return;
        }

        // 2 回目以降のチャンクでは _previousSample を index -1 として連続補間する。
        while (_phase < count - 1)
        {
            int idx = (int)Math.Floor(_phase);
            double frac = _phase - idx;
            float s0 = idx < 0 ? _previousSample : monoSamples[idx];
            float s1 = (idx + 1) < 0 ? _previousSample : monoSamples[idx + 1];
            float interpolated = (float)(s0 + ((s1 - s0) * frac));
            EmitOutputSample(PcmResampler.FloatToInt16(interpolated), onFrameReady);
            _phase += _resampleStep;
        }

        _previousSample = monoSamples[count - 1];
        _phase -= count;
    }

    private float DownmixFrame(ReadOnlySpan<byte> frameBytes)
    {
        if (SourceChannels == 1)
        {
            return PcmResampler.ReadSampleAsFloat(frameBytes, SourceBitsPerSample, SourceIsIeeeFloat);
        }

        float sum = 0.0f;
        for (int ch = 0; ch < SourceChannels; ch++)
        {
            sum += PcmResampler.ReadSampleAsFloat(
                frameBytes.Slice(ch * _bytesPerSample, _bytesPerSample),
                SourceBitsPerSample,
                SourceIsIeeeFloat);
        }

        return sum / SourceChannels;
    }

    private void EmitOutputSample(short sample, Action<byte[]> onFrameReady)
    {
        BinaryPrimitives.WriteInt16LittleEndian(_outputFrameBuffer.AsSpan(_outputSampleCount * 2, 2), sample);
        _outputSampleCount++;

        if (_outputSampleCount == FrameSamples)
        {
            var completedFrame = new byte[FrameBytes];
            Buffer.BlockCopy(_outputFrameBuffer, 0, completedFrame, 0, FrameBytes);
            _outputSampleCount = 0;
            onFrameReady(completedFrame);
        }
    }
}

/// <summary>
/// 内部統一フォーマット（48 kHz / 16-bit Signed PCM / Mono）から
/// WASAPI レンダー出力先フォーマット（IEEE Float 32-bit / PCM 16-bit、任意チャンネル・サンプルレート）へ変換する。
/// </summary>
public sealed class RenderFormatConverter
{
    private const int SourceSampleRate = ProtocolConstants.DefaultAudioSampleRate;
    private const int SourceBytesPerSample = ProtocolConstants.DefaultAudioBitsPerSample / 8;

    private readonly int _targetBytesPerSample;
    private readonly double _resampleStep;

    private double _phase;
    private float _previousSample;
    private bool _hasPreviousSample;

    public RenderFormatConverter(int sampleRate, int channels, int bitsPerSample, bool isIeeeFloat)
    {
        PcmResampler.ValidateFormat(sampleRate, channels, bitsPerSample, isIeeeFloat);

        TargetSampleRate = sampleRate;
        TargetChannels = channels;
        TargetBitsPerSample = bitsPerSample;
        TargetIsIeeeFloat = isIeeeFloat;

        _targetBytesPerSample = bitsPerSample / 8;
        BytesPerTargetFrame = channels * _targetBytesPerSample;
        _resampleStep = (double)SourceSampleRate / sampleRate;
    }

    public int TargetSampleRate { get; }
    public int TargetChannels { get; }
    public int TargetBitsPerSample { get; }
    public bool TargetIsIeeeFloat { get; }
    public int BytesPerTargetFrame { get; }

    /// <summary>
    /// 指定フレーム数（1 フレーム = 10 ms）に相当するターゲットフォーマットの無音バイト長を返す。
    /// </summary>
    public int GetSilenceByteCount(int frameCount10Ms)
    {
        if (frameCount10Ms < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(frameCount10Ms),
                frameCount10Ms,
                "フレーム数は 0 以上である必要があります。");
        }

        if (frameCount10Ms == 0)
        {
            return 0;
        }

        int totalSamples = checked((int)Math.Round(
            (double)TargetSampleRate * ProtocolConstants.DefaultAudioFrameDurationMs / 1000.0 * frameCount10Ms,
            MidpointRounding.AwayFromZero));

        return checked(totalSamples * BytesPerTargetFrame);
    }

    /// <summary>
    /// 入力バイト長に対して <see cref="Convert(ReadOnlySpan{byte}, Span{byte})"/> が書き込み得る最大バイト長を返す。
    /// </summary>
    public int GetMaxOutputByteCount(int inputByteCount)
    {
        if (inputByteCount <= 0)
        {
            return 0;
        }

        int sourceSamples = inputByteCount / SourceBytesPerSample;
        int maxOutputSamples = TargetSampleRate == SourceSampleRate
            ? sourceSamples
            : (int)Math.Ceiling((sourceSamples + 2) / _resampleStep) + 1;

        return checked(maxOutputSamples * BytesPerTargetFrame);
    }

    /// <summary>
    /// 統一 48 kHz / 16-bit PCM / Mono バイト列をターゲットフォーマットへ変換して出力先バッファへ書き込む。
    /// </summary>
    public int Convert(ReadOnlySpan<byte> unifiedPcm16Mono, Span<byte> destination)
    {
        int sourceSampleCount = unifiedPcm16Mono.Length / SourceBytesPerSample;
        if (sourceSampleCount == 0)
        {
            return 0;
        }

        int requiredMax = GetMaxOutputByteCount(unifiedPcm16Mono.Length);
        if (destination.Length < requiredMax)
        {
            throw new ArgumentException(
                $"出力バッファが不足しています。必要最大={requiredMax}B, 指定={destination.Length}B",
                nameof(destination));
        }

        // 高速パス: 48 kHz そのままの場合はリサンプリングなし。
        if (TargetSampleRate == SourceSampleRate)
        {
            int writeOffset = 0;
            for (int i = 0; i < sourceSampleCount; i++)
            {
                short sample = BinaryPrimitives.ReadInt16LittleEndian(unifiedPcm16Mono.Slice(i * 2, 2));
                WriteUpmixedFrame(destination.Slice(writeOffset, BytesPerTargetFrame), sample);
                writeOffset += BytesPerTargetFrame;
            }

            return writeOffset;
        }

        float[] monoBuffer = ArrayPool<float>.Shared.Rent(sourceSampleCount);
        try
        {
            for (int i = 0; i < sourceSampleCount; i++)
            {
                short sample = BinaryPrimitives.ReadInt16LittleEndian(unifiedPcm16Mono.Slice(i * 2, 2));
                monoBuffer[i] = PcmResampler.Int16ToFloat(sample);
            }

            return ResampleAndWrite(monoBuffer.AsSpan(0, sourceSampleCount), destination);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(monoBuffer);
        }
    }

    /// <summary>
    /// 統一 48 kHz / 16-bit PCM / Mono バイト列をターゲットフォーマットへ変換し、新規配列として返す。
    /// </summary>
    public byte[] Convert(ReadOnlySpan<byte> unifiedPcm16Mono)
    {
        int maxBytes = GetMaxOutputByteCount(unifiedPcm16Mono.Length);
        if (maxBytes == 0)
        {
            return Array.Empty<byte>();
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            int written = Convert(unifiedPcm16Mono, rented.AsSpan(0, maxBytes));
            if (written == 0)
            {
                return Array.Empty<byte>();
            }

            var result = new byte[written];
            Buffer.BlockCopy(rented, 0, result, 0, written);
            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// リサンプリング位相を初期化する。
    /// </summary>
    public void Reset()
    {
        _phase = 0.0;
        _previousSample = 0.0f;
        _hasPreviousSample = false;
    }

    private int ResampleAndWrite(ReadOnlySpan<float> monoSamples, Span<byte> destination)
    {
        int count = monoSamples.Length;
        int writeOffset = 0;

        if (!_hasPreviousSample)
        {
            while (_phase < count - 1)
            {
                int idx = (int)Math.Floor(_phase);
                double frac = _phase - idx;
                float s0 = monoSamples[idx];
                float s1 = monoSamples[idx + 1];
                float interpolated = (float)(s0 + ((s1 - s0) * frac));

                WriteUpmixedFloatFrame(destination.Slice(writeOffset, BytesPerTargetFrame), interpolated);
                writeOffset += BytesPerTargetFrame;
                _phase += _resampleStep;
            }

            _previousSample = monoSamples[count - 1];
            _hasPreviousSample = true;
            _phase -= count;
            return writeOffset;
        }

        while (_phase < count - 1)
        {
            int idx = (int)Math.Floor(_phase);
            double frac = _phase - idx;
            float s0 = idx < 0 ? _previousSample : monoSamples[idx];
            float s1 = (idx + 1) < 0 ? _previousSample : monoSamples[idx + 1];
            float interpolated = (float)(s0 + ((s1 - s0) * frac));

            WriteUpmixedFloatFrame(destination.Slice(writeOffset, BytesPerTargetFrame), interpolated);
            writeOffset += BytesPerTargetFrame;
            _phase += _resampleStep;
        }

        _previousSample = monoSamples[count - 1];
        _phase -= count;
        return writeOffset;
    }

    private void WriteUpmixedFrame(Span<byte> frameDestination, short pcm16Sample)
    {
        if (!TargetIsIeeeFloat && TargetBitsPerSample == 16)
        {
            for (int ch = 0; ch < TargetChannels; ch++)
            {
                short channelSample = ch < 2 ? pcm16Sample : (short)0;
                BinaryPrimitives.WriteInt16LittleEndian(
                    frameDestination.Slice(ch * _targetBytesPerSample, _targetBytesPerSample),
                    channelSample);
            }

            return;
        }

        WriteUpmixedFloatFrame(frameDestination, PcmResampler.Int16ToFloat(pcm16Sample));
    }

    private void WriteUpmixedFloatFrame(Span<byte> frameDestination, float monoSample)
    {
        for (int ch = 0; ch < TargetChannels; ch++)
        {
            // Mono はそのまま、Stereo / Multi-channel は L/R（ch 0, 1）へ複製し、その他チャンネルは無音とする。
            float channelSample = ch < 2 ? monoSample : 0.0f;
            PcmResampler.WriteSampleFromFloat(
                frameDestination.Slice(ch * _targetBytesPerSample, _targetBytesPerSample),
                channelSample,
                TargetBitsPerSample,
                TargetIsIeeeFloat);
        }
    }
}
