using System.Buffers.Binary;
using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Platform.Windows.Audio;
using InputDeviceSharing.Protocol;
using NAudio.Wave;

namespace InputDeviceSharing.Platform.Windows.Tests;

public sealed class PcmResamplerTests
{
    [Fact]
    public void UnifiedAudioFormat_MatchesProtocolConstants()
    {
        MediaFormat format = PcmResampler.UnifiedAudioFormat;

        Assert.Equal(MediaKind.Audio, format.Kind);
        Assert.Equal(CodecId.PcmS16Le, format.CodecId);
        Assert.Equal(48_000, format.SampleRate);
        Assert.Equal(1, format.Channels);
        Assert.Equal(16, format.BitsPerSample);
    }

    [Fact]
    public void IsIeeeFloat_DetectsFloatAndPcmFormats()
    {
        Assert.True(PcmResampler.IsIeeeFloat(WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2)));
        Assert.False(PcmResampler.IsIeeeFloat(new WaveFormat(48_000, 16, 2)));
    }

    [Fact]
    public void CaptureFrameAccumulator_48kFloat32Stereo_AveragesChannelsClampsAndPreservesAmplitude()
    {
        var accumulator = new CaptureFrameAccumulator(
            sampleRate: 48_000,
            channels: 2,
            bitsPerSample: 32,
            isIeeeFloat: true);

        // 480 ステレオサンプル（10 ms = 1 フレーム分）を作成
        var input = new byte[480 * 2 * sizeof(float)];
        WriteStereoFloatFrame(input, 0, 0.0f, 0.0f);         // 0
        WriteStereoFloatFrame(input, 1, 0.5f, 0.5f);         // +0.5 -> +16384
        WriteStereoFloatFrame(input, 2, -0.5f, -0.5f);       // -0.5 -> -16384
        WriteStereoFloatFrame(input, 3, 1.0f, 0.0f);         // avg +0.5 -> +16384
        WriteStereoFloatFrame(input, 4, 0.75f, -0.75f);      // avg 0.0 -> 0
        WriteStereoFloatFrame(input, 5, 1.0f, 1.0f);         // +1.0 -> +32767
        WriteStereoFloatFrame(input, 6, -1.0f, -1.0f);       // -1.0 -> -32768
        WriteStereoFloatFrame(input, 7, 2.5f, 1.8f);         // clamp > 1.0 -> +32767
        WriteStereoFloatFrame(input, 8, -3.0f, -1.5f);       // clamp < -1.0 -> -32768
        WriteStereoFloatFrame(input, 9, float.NaN, 0.5f);    // NaN -> 0

        IReadOnlyList<byte[]> frames = accumulator.Process(input);

        byte[] frame = Assert.Single(frames);
        Assert.Equal(ProtocolConstants.DefaultAudioFrameBytes, frame.Length);
        Assert.Equal(0, accumulator.BufferedSampleCount);

        Assert.Equal((short)0, ReadInt16(frame, 0));
        Assert.Equal((short)16384, ReadInt16(frame, 1));
        Assert.Equal((short)-16384, ReadInt16(frame, 2));
        Assert.Equal((short)16384, ReadInt16(frame, 3));
        Assert.Equal((short)0, ReadInt16(frame, 4));
        Assert.Equal(short.MaxValue, ReadInt16(frame, 5));
        Assert.Equal(short.MinValue, ReadInt16(frame, 6));
        Assert.Equal(short.MaxValue, ReadInt16(frame, 7));
        Assert.Equal(short.MinValue, ReadInt16(frame, 8));
        Assert.Equal((short)0, ReadInt16(frame, 9));
    }

    [Fact]
    public void CaptureFrameAccumulator_UnevenChunkSizes_EmitsExact960ByteFrames()
    {
        var accumulator = new CaptureFrameAccumulator(
            sampleRate: 48_000,
            channels: 2,
            bitsPerSample: 32,
            isIeeeFloat: true);

        // 3 フレーム分 = 1440 サンプル = 11520 バイト
        const int totalSamples = 480 * 3;
        var allBytes = new byte[totalSamples * 2 * sizeof(float)];
        for (int i = 0; i < totalSamples; i++)
        {
            float sample = MathF.Sin(2.0f * MathF.PI * 1000.0f * i / 48_000.0f) * 0.5f;
            WriteStereoFloatFrame(allBytes, i, sample, sample);
        }

        // フレーム境界をまたぐ不均一なチャンクサイズ（非サンプル整列サイズ含む）で供給
        int[] chunkSizes = [13, 777, 1003, 2500, 4096, 17, 3114];
        Assert.Equal(allBytes.Length, chunkSizes.Sum());

        var emitted = new List<byte[]>();
        int offset = 0;
        foreach (int chunkSize in chunkSizes)
        {
            accumulator.Process(allBytes.AsSpan(offset, chunkSize), emitted.Add);
            offset += chunkSize;
        }

        Assert.Equal(3, emitted.Count);
        Assert.All(emitted, frame => Assert.Equal(960, frame.Length));
        Assert.Equal(0, accumulator.BufferedSampleCount);

        // 全サンプル値が連続波形と一致することを検証
        for (int f = 0; f < 3; f++)
        {
            for (int s = 0; s < 480; s++)
            {
                int globalIndex = (f * 480) + s;
                float expectedFloat = MathF.Sin(2.0f * MathF.PI * 1000.0f * globalIndex / 48_000.0f) * 0.5f;
                short expected = (short)Math.Round(expectedFloat * 32767.0f, MidpointRounding.AwayFromZero);
                short actual = ReadInt16(emitted[f], s);
                Assert.InRange(Math.Abs(actual - expected), 0, 1);
            }
        }
    }

    [Fact]
    public void CaptureFrameAccumulator_44100HzFloat32StereoTo48kMono_ResamplesAccuratelyAcrossCallbacks()
    {
        const int sourceRate = 44_100;
        const double frequencyHz = 440.0;
        const float amplitude = 0.6f;

        var accumulator = new CaptureFrameAccumulator(
            sampleRate: sourceRate,
            channels: 2,
            bitsPerSample: 32,
            isIeeeFloat: true);

        // 0.5 秒 + 端数（22,055 サンプル）を複数コールバックに分けて投入
        const int totalSourceSamples = 22_055;
        var sourceBytes = new byte[totalSourceSamples * 2 * sizeof(float)];
        for (int i = 0; i < totalSourceSamples; i++)
        {
            float sample = (float)(Math.Sin(2.0 * Math.PI * frequencyHz * i / sourceRate) * amplitude);
            WriteStereoFloatFrame(sourceBytes, i, sample, sample);
        }

        var frames = new List<byte[]>();
        const int chunkSamples = 441; // 10 ms ごとに供給
        const int chunkBytes = chunkSamples * 2 * sizeof(float);
        for (int offset = 0; offset < sourceBytes.Length; offset += chunkBytes)
        {
            int len = Math.Min(chunkBytes, sourceBytes.Length - offset);
            accumulator.Process(sourceBytes.AsSpan(offset, len), frames.Add);
        }

        // 0.5 秒（24,000 サンプル = 50 フレーム）が出力されること
        Assert.Equal(50, frames.Count);
        Assert.All(frames, frame => Assert.Equal(960, frame.Length));

        // 出力 48 kHz 波形と理論 440 Hz サイン波の RMS 誤差を検証
        double squaredErrorSum = 0.0;
        int totalOutputSamples = frames.Count * 480;
        for (int f = 0; f < frames.Count; f++)
        {
            for (int s = 0; s < 480; s++)
            {
                int outIndex = (f * 480) + s;
                double expected = Math.Sin(2.0 * Math.PI * frequencyHz * outIndex / 48_000.0) * amplitude;
                double actual = ReadInt16(frames[f], s) / 32767.0;
                double diff = actual - expected;
                squaredErrorSum += diff * diff;
            }
        }

        double rmsError = Math.Sqrt(squaredErrorSum / totalOutputSamples);
        Assert.True(rmsError < 0.005, $"Expected low resampling RMS error (<0.005), got {rmsError:F6}");
    }

    [Fact]
    public void RenderFormatConverter_48kMonoTo48kFloat32Stereo_DuplicatesMonoAndPreservesSilence()
    {
        var converter = new RenderFormatConverter(
            sampleRate: 48_000,
            channels: 2,
            bitsPerSample: 32,
            isIeeeFloat: true);

        // 無音フレーム -> 全ゼロ出力
        var silenceInput = new byte[ProtocolConstants.DefaultAudioFrameBytes];
        byte[] silenceOutput = converter.Convert(silenceInput);
        Assert.Equal(480 * 2 * sizeof(float), silenceOutput.Length);
        Assert.All(silenceOutput, b => Assert.Equal(0, b));

        // 既知振幅の検証
        var input = new byte[ProtocolConstants.DefaultAudioFrameBytes];
        WriteInt16(input, 0, 0);
        WriteInt16(input, 1, 16384);
        WriteInt16(input, 2, -16384);
        WriteInt16(input, 3, short.MaxValue);
        WriteInt16(input, 4, short.MinValue);

        byte[] output = converter.Convert(input);
        Assert.Equal(3840, output.Length);

        AssertStereoFloat(output, 0, 0.0f, 1e-6f);
        AssertStereoFloat(output, 1, 0.5f, 1e-4f);
        AssertStereoFloat(output, 2, -0.5f, 1e-4f);
        AssertStereoFloat(output, 3, 1.0f, 1e-6f);
        AssertStereoFloat(output, 4, -1.0f, 1e-6f);
    }

    [Fact]
    public void RenderFormatConverter_48kMonoTo44100HzFloat32Stereo_ResamplesAccuratelyAndPreservesSilence()
    {
        const double frequencyHz = 500.0;
        const float amplitude = 0.7f;

        var converter = new RenderFormatConverter(
            sampleRate: 44_100,
            channels: 2,
            bitsPerSample: 32,
            isIeeeFloat: true);

        // 無音 10 ms フレーム -> 厳密に 441 ステレオサンプル（3528 バイト）の無音
        byte[] silenceOut = converter.Convert(new byte[ProtocolConstants.DefaultAudioFrameBytes]);
        Assert.Equal(441 * 2 * sizeof(float), silenceOut.Length);
        Assert.All(silenceOut, b => Assert.Equal(0, b));

        converter.Reset();

        // 20 フレーム（200 ms = 9600 サンプル @ 48 kHz）を 10 ms ずつ変換
        var allLeft = new List<float>();
        for (int frameIndex = 0; frameIndex < 20; frameIndex++)
        {
            var input = new byte[ProtocolConstants.DefaultAudioFrameBytes];
            for (int s = 0; s < 480; s++)
            {
                int globalIndex = (frameIndex * 480) + s;
                double val = Math.Sin(2.0 * Math.PI * frequencyHz * globalIndex / 48_000.0) * amplitude;
                short sample = (short)Math.Round(val * 32767.0, MidpointRounding.AwayFromZero);
                WriteInt16(input, s, sample);
            }

            byte[] output = converter.Convert(input);
            int sampleCount = output.Length / (2 * sizeof(float));
            Assert.Equal(441, sampleCount);

            for (int i = 0; i < sampleCount; i++)
            {
                float left = BinaryPrimitives.ReadSingleLittleEndian(output.AsSpan(i * 8, 4));
                float right = BinaryPrimitives.ReadSingleLittleEndian(output.AsSpan((i * 8) + 4, 4));
                Assert.Equal(left, right);
                allLeft.Add(left);
            }
        }

        Assert.Equal(20 * 441, allLeft.Count);

        double squaredErrorSum = 0.0;
        for (int i = 0; i < allLeft.Count; i++)
        {
            double expected = Math.Sin(2.0 * Math.PI * frequencyHz * i / 44_100.0) * amplitude;
            double diff = allLeft[i] - expected;
            squaredErrorSum += diff * diff;
        }

        double rmsError = Math.Sqrt(squaredErrorSum / allLeft.Count);
        Assert.True(rmsError < 0.005, $"Expected low render resampling RMS error (<0.005), got {rmsError:F6}");
    }

    [Fact]
    public void RenderFormatConverter_48kMonoTo16BitPcmStereoAndMultichannel_ConvertsAccurately()
    {
        // 16-bit PCM Stereo
        var stereoConverter = new RenderFormatConverter(
            sampleRate: 48_000,
            channels: 2,
            bitsPerSample: 16,
            isIeeeFloat: false);

        var input = new byte[ProtocolConstants.DefaultAudioFrameBytes];
        WriteInt16(input, 0, 0);
        WriteInt16(input, 1, 12345);
        WriteInt16(input, 2, -23456);
        WriteInt16(input, 3, short.MaxValue);
        WriteInt16(input, 4, short.MinValue);

        byte[] stereoOutput = stereoConverter.Convert(input);
        Assert.Equal(480 * 2 * sizeof(short), stereoOutput.Length);
        Assert.Equal((short)0, ReadInt16(stereoOutput, 0));
        Assert.Equal((short)0, ReadInt16(stereoOutput, 1));
        Assert.Equal((short)12345, ReadInt16(stereoOutput, 2));
        Assert.Equal((short)12345, ReadInt16(stereoOutput, 3));
        Assert.Equal((short)-23456, ReadInt16(stereoOutput, 4));
        Assert.Equal((short)-23456, ReadInt16(stereoOutput, 5));
        Assert.Equal(short.MaxValue, ReadInt16(stereoOutput, 6));
        Assert.Equal(short.MaxValue, ReadInt16(stereoOutput, 7));
        Assert.Equal(short.MinValue, ReadInt16(stereoOutput, 8));
        Assert.Equal(short.MinValue, ReadInt16(stereoOutput, 9));

        // 5.1 (6ch) Float32: L/R へ複製し ch 2..5 は無音
        var surroundConverter = new RenderFormatConverter(
            sampleRate: 48_000,
            channels: 6,
            bitsPerSample: 32,
            isIeeeFloat: true);

        byte[] surroundOutput = surroundConverter.Convert(input.AsSpan(0, 4)); // 2 サンプル
        Assert.Equal(2 * 6 * sizeof(float), surroundOutput.Length);
        int secondFrameOffset = 6 * sizeof(float);
        float ch0 = BinaryPrimitives.ReadSingleLittleEndian(surroundOutput.AsSpan(secondFrameOffset + 0, 4));
        float ch1 = BinaryPrimitives.ReadSingleLittleEndian(surroundOutput.AsSpan(secondFrameOffset + 4, 4));
        Assert.Equal(ch0, ch1);
        Assert.InRange(Math.Abs(ch0 - (12345.0f / 32767.0f)), 0.0f, 1e-5f);
        for (int ch = 2; ch < 6; ch++)
        {
            float val = BinaryPrimitives.ReadSingleLittleEndian(surroundOutput.AsSpan(secondFrameOffset + (ch * 4), 4));
            Assert.Equal(0.0f, val);
        }
    }

    [Theory]
    [InlineData(48_000, 2, 32, true, 1, 3840)]
    [InlineData(48_000, 2, 32, true, 3, 11_520)]
    [InlineData(44_100, 2, 32, true, 1, 3528)]
    [InlineData(48_000, 2, 16, false, 1, 1920)]
    [InlineData(48_000, 1, 16, false, 1, 960)]
    [InlineData(48_000, 2, 32, true, 0, 0)]
    public void RenderFormatConverter_GetSilenceByteCount_ReturnsExpectedBlockAlignedLength(
        int sampleRate,
        int channels,
        int bitsPerSample,
        bool isIeeeFloat,
        int frameCount10Ms,
        int expectedBytes)
    {
        var converter = new RenderFormatConverter(sampleRate, channels, bitsPerSample, isIeeeFloat);

        int actual = converter.GetSilenceByteCount(frameCount10Ms);

        Assert.Equal(expectedBytes, actual);
        Assert.Equal(0, actual % converter.BytesPerTargetFrame);
    }

    [Fact]
    public void CaptureFrameAccumulator_16BitPcmMonoAndStereo_ConvertsAndDownmixesAccurately()
    {
        // 48 kHz 16-bit PCM Mono パススルー
        var monoAcc = new CaptureFrameAccumulator(48_000, channels: 1, bitsPerSample: 16, isIeeeFloat: false);
        var monoInput = new byte[ProtocolConstants.DefaultAudioFrameBytes];
        for (int i = 0; i < 480; i++)
        {
            WriteInt16(monoInput, i, (short)((i - 240) * 100));
        }

        byte[] monoFrame = Assert.Single(monoAcc.Process(monoInput));
        Assert.Equal(monoInput, monoFrame);

        // 48 kHz 16-bit PCM Stereo ダウンミックス
        var stereoAcc = new CaptureFrameAccumulator(48_000, channels: 2, bitsPerSample: 16, isIeeeFloat: false);
        var stereoInput = new byte[480 * 2 * sizeof(short)];
        WriteInt16(stereoInput, 0, 20000);
        WriteInt16(stereoInput, 1, 10000); // avg ~ 15000
        WriteInt16(stereoInput, 2, -20000);
        WriteInt16(stereoInput, 3, 20000); // avg ~ 0

        byte[] stereoFrame = Assert.Single(stereoAcc.Process(stereoInput));
        Assert.InRange(Math.Abs(ReadInt16(stereoFrame, 0) - 15000), 0, 1);
        Assert.InRange(Math.Abs(ReadInt16(stereoFrame, 1)), 0, 1);
    }

    [Fact]
    public void CaptureFrameAccumulator_96kFloat32StereoTo48kMono_DownsamplesAccurately()
    {
        const int sourceRate = 96_000;
        const double frequencyHz = 1000.0;
        const float amplitude = 0.5f;

        var accumulator = new CaptureFrameAccumulator(sourceRate, channels: 2, bitsPerSample: 32, isIeeeFloat: true);

        // 0.1 秒 + 端数 = 9,604 サンプル @ 96 kHz -> 4,800 サンプル（10 フレーム）@ 48 kHz
        const int totalSourceSamples = 9_604;
        var sourceBytes = new byte[totalSourceSamples * 2 * sizeof(float)];
        for (int i = 0; i < totalSourceSamples; i++)
        {
            float sample = (float)(Math.Sin(2.0 * Math.PI * frequencyHz * i / sourceRate) * amplitude);
            WriteStereoFloatFrame(sourceBytes, i, sample, sample);
        }

        IReadOnlyList<byte[]> frames = accumulator.Process(sourceBytes);
        Assert.Equal(10, frames.Count);

        double squaredErrorSum = 0.0;
        for (int f = 0; f < frames.Count; f++)
        {
            for (int s = 0; s < 480; s++)
            {
                int outIndex = (f * 480) + s;
                double expected = Math.Sin(2.0 * Math.PI * frequencyHz * outIndex / 48_000.0) * amplitude;
                double actual = ReadInt16(frames[f], s) / 32767.0;
                double diff = actual - expected;
                squaredErrorSum += diff * diff;
            }
        }

        double rmsError = Math.Sqrt(squaredErrorSum / (frames.Count * 480));
        Assert.True(rmsError < 0.002, $"Expected low downsampling RMS error (<0.002), got {rmsError:F6}");
    }

    [Fact]
    public void RenderFormatConverter_GetSilenceByteCount_NegativeFramesThrows()
    {
        var converter = new RenderFormatConverter(48_000, 2, 32, isIeeeFloat: true);

        Assert.Throws<ArgumentOutOfRangeException>(() => converter.GetSilenceByteCount(-1));
    }

    private static void WriteStereoFloatFrame(Span<byte> buffer, int sampleIndex, float left, float right)
    {
        int offset = sampleIndex * 2 * sizeof(float);
        BinaryPrimitives.WriteSingleLittleEndian(buffer.Slice(offset, 4), left);
        BinaryPrimitives.WriteSingleLittleEndian(buffer.Slice(offset + 4, 4), right);
    }

    private static void WriteInt16(Span<byte> buffer, int sampleIndex, short value)
    {
        BinaryPrimitives.WriteInt16LittleEndian(buffer.Slice(sampleIndex * 2, 2), value);
    }

    private static short ReadInt16(ReadOnlySpan<byte> buffer, int sampleIndex)
    {
        return BinaryPrimitives.ReadInt16LittleEndian(buffer.Slice(sampleIndex * 2, 2));
    }

    private static void AssertStereoFloat(ReadOnlySpan<byte> buffer, int sampleIndex, float expected, float tolerance)
    {
        int offset = sampleIndex * 2 * sizeof(float);
        float left = BinaryPrimitives.ReadSingleLittleEndian(buffer.Slice(offset, 4));
        float right = BinaryPrimitives.ReadSingleLittleEndian(buffer.Slice(offset + 4, 4));

        Assert.InRange(Math.Abs(left - expected), 0.0f, tolerance);
        Assert.Equal(left, right);
    }
}
