using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Channels;
using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Core.Audio;
using InputDeviceSharing.Core.Routing;
using InputDeviceSharing.Platform.Windows.Audio;
using InputDeviceSharing.Protocol;
using InputDeviceSharing.Transport;
using NAudio.Wave;

namespace InputDeviceSharing.Platform.Windows.Tests;

/// <summary>
/// 連続 440 Hz サイン波を使って、Windows 15.6ms タイマージッタ・WASAPI 20ms DMA 読み出し・
/// 実時間 UDP 暗号化転送を通しても途切れ・64Hz チョッピング・波形破綻が起きないことを検証する音声品質テスト。
/// </summary>
public sealed class AudioPlayoutQualityTests
{
    [Fact]
    public void SmoothingWaveProvider_20msWasapiPullsWithJitteredBursts_PreservesContinuousSineWaveWithZeroDropouts()
    {
        var mixFormat = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);
        var captureAcc = new CaptureFrameAccumulator(48_000, 2, 32, isIeeeFloat: true);
        var renderConv = new RenderFormatConverter(48_000, 2, 32, isIeeeFloat: true);
        var waveProvider = new SmoothingWaveProvider(
            mixFormat,
            prebufferMilliseconds: 30,
            bufferDurationMilliseconds: 300,
            maxBufferedMillisecondsBeforeTrim: 160);

        // 48 kHz Stereo Float32 で 600 ms 分の 440 Hz サイン波を生成
        const int totalFrames10Ms = 60;
        const int samplesPer10Ms = 480;
        const double freq = 440.0;
        const float amplitude = 0.5f;

        var unifiedFrames = new List<byte[]>(totalFrames10Ms);
        int sampleIndex = 0;
        for (int f = 0; f < totalFrames10Ms; f++)
        {
            byte[] srcChunk = new byte[samplesPer10Ms * 2 * sizeof(float)];
            for (int i = 0; i < samplesPer10Ms; i++)
            {
                float s = (float)(Math.Sin(2.0 * Math.PI * freq * sampleIndex / 48_000.0) * amplitude);
                sampleIndex++;
                int bytePos = i * 8;
                BinaryPrimitives.WriteSingleLittleEndian(srcChunk.AsSpan(bytePos, 4), s);
                BinaryPrimitives.WriteSingleLittleEndian(srcChunk.AsSpan(bytePos + 4, 4), s);
            }

            captureAcc.Process(srcChunk, unifiedFrames.Add);
        }

        Assert.Equal(totalFrames10Ms, unifiedFrames.Count);

        // 15.6ms 間隔相当の不均等バースト（1f, 2f, 1f, 2f... 平均 100f/s）で投入しつつ、
        // WASAPI 20ms (960 サンプル * 8B = 7680B) ごとに読み出す
        int bytesPer20Ms = 960 * mixFormat.BlockAlign;
        byte[] dmaChunk = new byte[bytesPer20Ms];
        var renderedLeftSamples = new List<float>();

        int pushedIndex = 0;
        // まず 40ms (4 フレーム) プリバッファ投入
        for (int i = 0; i < 4; i++)
        {
            byte[] rendered = renderConv.Convert(unifiedFrames[pushedIndex++]);
            waveProvider.EnqueueAudio(rendered, 0, rendered.Length);
        }

        // 以降 20ms ごとに 20ms 読み出し＋2 フレーム投入（15.6ms ジッタを模擬して 1/3/1/3 に揺らす）
        int[] jitterPattern = [1, 3, 1, 3, 2, 2];
        int step = 0;
        while (pushedIndex < totalFrames10Ms)
        {
            int read = waveProvider.Read(dmaChunk, 0, dmaChunk.Length);
            Assert.Equal(dmaChunk.Length, read);

            for (int i = 0; i < 960; i++)
            {
                renderedLeftSamples.Add(BinaryPrimitives.ReadSingleLittleEndian(dmaChunk.AsSpan(i * 8, 4)));
            }

            int pushNow = jitterPattern[step % jitterPattern.Length];
            step++;
            for (int k = 0; k < pushNow && pushedIndex < totalFrames10Ms; k++)
            {
                byte[] rendered = renderConv.Convert(unifiedFrames[pushedIndex++]);
                waveProvider.EnqueueAudio(rendered, 0, rendered.Length);
            }
        }

        // 検証: 400ms (19,200 サンプル) 以上が途切れゼロ・クリックゼロの連続サイン波であること
        Assert.True(renderedLeftSamples.Count >= 19_200);

        // 440Hz, 振幅 0.5 の隣接サンプル最大変化量は 2*pi*440/48000 * 0.5 ≒ 0.0288
        double maxStepDiff = 0.0;
        int consecutiveZeroRuns = 0;
        int maxZeroRun = 0;

        for (int i = 1; i < renderedLeftSamples.Count; i++)
        {
            double diff = Math.Abs(renderedLeftSamples[i] - renderedLeftSamples[i - 1]);
            if (diff > maxStepDiff)
            {
                maxStepDiff = diff;
            }

            if (Math.Abs(renderedLeftSamples[i]) < 1e-6f)
            {
                consecutiveZeroRuns++;
                if (consecutiveZeroRuns > maxZeroRun)
                {
                    maxZeroRun = consecutiveZeroRuns;
                }
            }
            else
            {
                consecutiveZeroRuns = 0;
            }
        }

        // 5.6ms 無音チョッピングや位相飛びがあれば maxStepDiff > 0.3 / maxZeroRun > 100 になる
        Assert.True(maxStepDiff < 0.045, $"波形に不連続なクリック/飛びがあります: maxStepDiff={maxStepDiff:F4}");
        Assert.True(maxZeroRun < 10, $"途中に無音ドロップ区間が発生しました: maxZeroRun={maxZeroRun} samples");
    }

    [Fact]
    public void SmoothingWaveProvider_ResetToSilence_ImmediatelyOutputsPureZeros()
    {
        var mixFormat = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);
        var waveProvider = new SmoothingWaveProvider(mixFormat, prebufferMilliseconds: 20);

        byte[] loud = new byte[960 * mixFormat.BlockAlign];
        for (int i = 0; i < 960 * 2; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(loud.AsSpan(i * 4, 4), 0.4f);
        }

        waveProvider.EnqueueAudio(loud, 0, loud.Length);
        waveProvider.EnqueueAudio(loud, 0, loud.Length);

        byte[] outBuf = new byte[480 * mixFormat.BlockAlign];
        waveProvider.Read(outBuf, 0, outBuf.Length);
        Assert.Contains(outBuf, b => b != 0);

        waveProvider.ResetToSilence();
        waveProvider.Read(outBuf, 0, outBuf.Length);
        Assert.All(outBuf, b => Assert.Equal((byte)0, b));
    }

    [Fact]
    public void SmoothingWaveProvider_Read_UpdatesLastReadTimestampForStallWatchdog()
    {
        var mixFormat = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);
        var waveProvider = new SmoothingWaveProvider(mixFormat, prebufferMilliseconds: 20);
        long initialTicks = waveProvider.LastReadTimestampTicks;

        Thread.Sleep(5);
        byte[] outBuf = new byte[480 * mixFormat.BlockAlign];
        waveProvider.Read(outBuf, 0, outBuf.Length);

        Assert.True(waveProvider.LastReadTimestampTicks > initialTicks);
    }

    [Fact]
    public async Task RealTimeEncryptedUdpPlayout_500msContinuousSineWave_ZeroOverflowAndContinuousWaveform()
    {
        var hostPeer = new PeerId("host-rt-audio");
        var clientPeer = new PeerId("client-rt-audio");
        const string psk = "rt-sine-wave-quality-psk";

        await using var tcpServer = new SecureTcpServer(IPAddress.Loopback, 0, psk, clientPeer);
        var tcpClient = new SecureTcpClient();
        var acceptTask = tcpServer.AcceptSessionAsync();
        await using var hostSession = (SecureTcpSession)await tcpClient.ConnectAsync("127.0.0.1", tcpServer.BoundPort, psk, hostPeer);
        await using var clientSession = (SecureTcpSession)await acceptTask;

        byte[] udpKey = new byte[AesGcmMediaPacketCipher.KeySize];
        hostSession.CopyUdpMediaKey(udpKey);

        await using var clientUdp = new SecureUdpMediaTransport(IPAddress.Loopback, 0, clientSession.SessionId, udpKey);
        await using var hostUdp = new SecureUdpMediaTransport(
            IPAddress.Loopback,
            0,
            hostSession.SessionId,
            udpKey,
            new IPEndPoint(IPAddress.Loopback, clientUdp.BoundPort));
        CryptographicOperations.ZeroMemory(udpKey);

        await using var source = new RealtimeSyntheticSource();
        await using var sink = new RecordingPcmSink();
        var codec = new PcmS16LeCodec();
        var jitter = new AudioJitterBuffer();

        await using var sender = new HostAudioSender(source, hostUdp, hostSession, codec, clientPeer, hostSession.SessionId);
        await using var receiver = new ClientAudioReceiver(clientUdp, sink, codec, jitter);

        sender.SetMode(AudioRoutingMode.PinToClient);
        await receiver.StartAsync("recording-sink");
        await sender.StartAsync("synthetic-mic");
        sender.SetRoutingState(RoutingState.RemoteActive, clientPeer);

        // 実時間 500ms にわたり 10ms ごと（計 50 フレーム）の連続 440Hz サイン波を送出
        const int totalFrames = 50;
        long origin = Stopwatch.GetTimestamp();
        int sampleIdx = 0;

        for (int f = 0; f < totalFrames; f++)
        {
            byte[] frame = new byte[ProtocolConstants.DefaultAudioFrameBytes];
            for (int i = 0; i < ProtocolConstants.DefaultAudioFrameSamples; i++)
            {
                short s = (short)Math.Round(Math.Sin(2.0 * Math.PI * 440.0 * sampleIdx / 48_000.0) * 16000.0);
                sampleIdx++;
                BinaryPrimitives.WriteInt16LittleEndian(frame.AsSpan(i * 2, 2), s);
            }

            source.Push(frame);

            TimeSpan nextTarget = TimeSpan.FromMilliseconds((f + 1) * 10);
            TimeSpan remaining = nextTarget - Stopwatch.GetElapsedTime(origin);
            if (remaining > TimeSpan.FromMilliseconds(1))
            {
                await Task.Delay(remaining);
            }
        }

        // 残りフレームがプレイアウトされるまで少し待つ
        await Task.Delay(120);

        Assert.Equal(0, jitter.DroppedOverflowFramesCount);
        Assert.True(receiver.ReceivedFramesCount >= 48, $"受信フレーム数が不足: {receiver.ReceivedFramesCount}");

        short[] samples = sink.GetAllNonZeroSamples();
        Assert.True(samples.Length >= 480 * 35, $"連続再生サンプル数が不足: {samples.Length}");

        // 再生波形の隣接サンプル差分が滑らかであること（440Hz, 振幅16000 -> 最大差分約 922）
        int maxJump = 0;
        for (int i = 1; i < samples.Length; i++)
        {
            int jump = Math.Abs(samples[i] - samples[i - 1]);
            if (jump > maxJump)
            {
                maxJump = jump;
            }
        }

        Assert.True(maxJump < 2500, $"実時間再生波形に途切れ・ジャンプを検知しました: maxJump={maxJump}");
    }

    private sealed class RealtimeSyntheticSource : IMediaSource
    {
        private readonly Channel<MediaFrame> _ch =
            Channel.CreateUnbounded<MediaFrame>();
        private uint _seq;

        public MediaFormat Format => PcmResampler.UnifiedAudioFormat;

        public Task StartAsync(string? deviceId, CancellationToken cancellationToken) => Task.CompletedTask;

        public void Push(byte[] pcm)
        {
            var header = new MediaFrameHeader(0, 1, MediaKind.Audio, CodecId.PcmS16Le, 0, ++_seq, _seq * 10_000L);
            _ch.Writer.TryWrite(new MediaFrame(header, pcm));
        }

        public IAsyncEnumerable<MediaFrame> ReadFramesAsync(CancellationToken cancellationToken)
            => _ch.Reader.ReadAllAsync(cancellationToken);

        public ValueTask DisposeAsync()
        {
            _ch.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingPcmSink : IMediaSink
    {
        private readonly Lock _lock = new();
        private readonly List<byte[]> _frames = [];

        public MediaFormat Format => PcmResampler.UnifiedAudioFormat;

        public Task OpenAsync(string deviceId, CancellationToken cancellationToken) => Task.CompletedTask;

        public void WriteFrame(ReadOnlySpan<byte> payload)
        {
            var copy = payload.ToArray();
            lock (_lock)
            {
                _frames.Add(copy);
            }
        }

        public void WriteSilence(int frameCount)
        {
        }

        public short[] GetAllNonZeroSamples()
        {
            lock (_lock)
            {
                var result = new List<short>();
                foreach (byte[] frame in _frames)
                {
                    bool anyNonZero = false;
                    for (int i = 0; i < frame.Length; i++)
                    {
                        if (frame[i] != 0)
                        {
                            anyNonZero = true;
                            break;
                        }
                    }

                    if (!anyNonZero)
                    {
                        continue;
                    }

                    for (int i = 0; i < frame.Length; i += 2)
                    {
                        result.Add(BinaryPrimitives.ReadInt16LittleEndian(frame.AsSpan(i, 2)));
                    }
                }

                return result.ToArray();
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
