using InputDeviceSharing.Core.Audio;
using InputDeviceSharing.Core.Routing;
using InputDeviceSharing.Core.Tests.Fakes;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Core.Tests;

public sealed class AudioRouterIntegrationTests
{
    private static readonly PeerId HostId = new("host-1");
    private static readonly PeerId ClientId = new("client-1");
    private static readonly PeerId OtherClientId = new("client-2");
    private const uint TestSessionId = 42;

    [Fact]
    public async Task FollowCursor_TransitionsBetweenLocalAndRemoteActive_GatesAudioAndSilenceCleanly()
    {
        await using var controlPair = new InMemoryTransportSessionPair(HostId, ClientId, TestSessionId);
        await using var mediaPair = new InMemoryMediaTransportPair();
        await using var mediaSource = new FakeMediaSource();
        await using var mediaSink = new FakeMediaSink();
        var codec = new PcmS16LeCodec();

        await using var sender = new HostAudioSender(
            mediaSource,
            mediaPair.HostTransport,
            controlPair.HostSession,
            codec,
            ClientId,
            TestSessionId);

        await using var receiver = new ClientAudioReceiver(
            mediaPair.ClientTransport,
            mediaSink,
            codec,
            new AudioJitterBuffer(targetBufferFrames: 2, maxBufferFrames: 12),
            playoutInterval: TimeSpan.FromMilliseconds(10),
            inactivitySilenceTimeout: TimeSpan.FromMilliseconds(250));

        using var controlForwardCts = new CancellationTokenSource();
        var controlForwardTask = ForwardControlMessagesAsync(
            controlPair.ClientSession,
            receiver,
            controlForwardCts.Token);

        var senderStates = new List<(AudioRoutingMode Mode, bool IsStreaming)>();
        sender.StateChanged += (mode, streaming) => senderStates.Add((mode, streaming));

        var receiverGateStates = new List<bool>();
        receiver.GateStateChanged += active => receiverGateStates.Add(active);

        await receiver.StartAsync("virtual-mic-1");
        await sender.StartAsync("host-mic-1");

        // 1. LocalActive: マイクは常時ウォームだがフレームは破棄され、子 PC は無音のみ出力
        sender.SetRoutingState(RoutingState.LocalActive, null);
        Assert.False(sender.IsStreaming);

        for (var i = 0; i < 6; i++)
        {
            mediaSource.PushPatternFrame(0x2A);
        }

        await WaitUntilAsync(() => mediaSink.SilenceFrameCount >= 3);
        Assert.Equal(0, sender.SentFramesCount);
        Assert.Empty(mediaPair.HostTransport.GetSentPackets());
        Assert.Equal(0, mediaSink.NonZeroWrittenFrameCount);
        Assert.False(receiver.IsGateActive);

        // 別ピア向けの RemoteActive でもこのターゲットには送出しない
        sender.SetRoutingState(RoutingState.RemoteActive, OtherClientId);
        Assert.False(sender.IsStreaming);
        mediaSource.PushPatternFrame(0x2B);
        await Task.Delay(30);
        Assert.Equal(0, sender.SentFramesCount);

        // 2. RemoteActive (ClientId): AudioGate(true) 送信 + 実 PCM 音声が子 PC で再生される
        sender.SetRoutingState(RoutingState.RemoteActive, ClientId);
        Assert.True(sender.IsStreaming);

        await WaitUntilAsync(() => receiver.IsGateActive);

        for (byte i = 1; i <= 8; i++)
        {
            mediaSource.PushPatternFrame((byte)(0x40 + i));
        }

        await WaitUntilAsync(() => mediaSink.NonZeroWrittenFrameCount >= 4);

        var playedFrames = mediaSink.GetNonZeroWrittenFrames();
        Assert.True(playedFrames.Count >= 4);
        Assert.All(playedFrames[0], b => Assert.Equal(0x41, b));
        Assert.True(sender.SentFramesCount >= 8);
        Assert.True(receiver.ReceivedFramesCount >= 8);

        // 3. LocalActive 復帰: AudioGate(false) 送信 -> 子 PC は即座に無音出力へ戻る
        sender.SetRoutingState(RoutingState.LocalActive, null);
        Assert.False(sender.IsStreaming);

        await WaitUntilAsync(() => !receiver.IsGateActive);

        var sentCountAtReturn = sender.SentFramesCount;
        mediaSink.ClearRecordedOutput();

        // 復帰後もマイクからフレームが来続けるが送信せず破棄する
        for (var i = 0; i < 6; i++)
        {
            mediaSource.PushPatternFrame(0x7F);
        }

        await WaitUntilAsync(() => mediaSink.SilenceFrameCount >= 4);

        Assert.Equal(sentCountAtReturn, sender.SentFramesCount);
        Assert.Equal(0, mediaSink.NonZeroWrittenFrameCount);

        // AudioGateMessage(true) -> AudioGateMessage(false) が制御チャネルに送られている
        var gates = controlPair.HostSession.GetSentMessages().OfType<AudioGateMessage>().ToArray();
        Assert.Equal([new AudioGateMessage(ClientId, true), new AudioGateMessage(ClientId, false)], gates);

        // マイク・仮想出力先は 1 回のみ起動（切替遅延 0ms 維持）
        Assert.Equal(1, mediaSource.StartCount);
        Assert.Equal(1, mediaSink.OpenCount);
        Assert.Contains((AudioRoutingMode.FollowCursor, true), senderStates);
        Assert.Contains((AudioRoutingMode.FollowCursor, false), senderStates);
        Assert.Equal([true, false], receiverGateStates);

        await controlForwardCts.CancelAsync();
        await AwaitIgnoreCancelAsync(controlForwardTask);
    }

    [Fact]
    public async Task PinToHost_EvenWhileRemoteActive_SendsZeroAudioAndOutputsOnlySilence()
    {
        await using var controlPair = new InMemoryTransportSessionPair(HostId, ClientId, TestSessionId);
        await using var mediaPair = new InMemoryMediaTransportPair();
        await using var mediaSource = new FakeMediaSource();
        await using var mediaSink = new FakeMediaSink();
        var codec = new PcmS16LeCodec();

        await using var sender = new HostAudioSender(
            mediaSource,
            mediaPair.HostTransport,
            controlPair.HostSession,
            codec,
            ClientId,
            TestSessionId);

        await using var receiver = new ClientAudioReceiver(
            mediaPair.ClientTransport,
            mediaSink,
            codec,
            playoutInterval: TimeSpan.FromMilliseconds(10));

        using var controlForwardCts = new CancellationTokenSource();
        var controlForwardTask = ForwardControlMessagesAsync(
            controlPair.ClientSession,
            receiver,
            controlForwardCts.Token);

        sender.SetMode(AudioRoutingMode.PinToHost);
        await receiver.StartAsync("virtual-mic-1");
        await sender.StartAsync("host-mic-1");

        sender.SetRoutingState(RoutingState.RemoteActive, ClientId);
        Assert.Equal(AudioRoutingMode.PinToHost, sender.Mode);
        Assert.False(sender.IsStreaming);

        for (var i = 0; i < 8; i++)
        {
            mediaSource.PushPatternFrame(0x55);
        }

        await WaitUntilAsync(() => mediaSink.SilenceFrameCount >= 4);

        Assert.Equal(0, sender.SentFramesCount);
        Assert.Empty(mediaPair.HostTransport.GetSentPackets());
        Assert.Equal(0, receiver.ReceivedFramesCount);
        Assert.Equal(0, mediaSink.NonZeroWrittenFrameCount);
        Assert.False(receiver.IsGateActive);

        await controlForwardCts.CancelAsync();
        await AwaitIgnoreCancelAsync(controlForwardTask);
    }

    [Fact]
    public async Task PinToClient_EvenWhileLocalActive_StreamsContinuouslyAndLiveSwitchesToPinToHost()
    {
        await using var controlPair = new InMemoryTransportSessionPair(HostId, ClientId, TestSessionId);
        await using var mediaPair = new InMemoryMediaTransportPair();
        await using var mediaSource = new FakeMediaSource();
        await using var mediaSink = new FakeMediaSink();
        var codec = new PcmS16LeCodec();

        await using var sender = new HostAudioSender(
            mediaSource,
            mediaPair.HostTransport,
            controlPair.HostSession,
            codec,
            ClientId,
            TestSessionId);

        await using var receiver = new ClientAudioReceiver(
            mediaPair.ClientTransport,
            mediaSink,
            codec,
            playoutInterval: TimeSpan.FromMilliseconds(10));

        using var controlForwardCts = new CancellationTokenSource();
        var controlForwardTask = ForwardControlMessagesAsync(
            controlPair.ClientSession,
            receiver,
            controlForwardCts.Token);

        await receiver.StartAsync("virtual-mic-1");
        await sender.StartAsync("host-mic-1");

        sender.SetRoutingState(RoutingState.LocalActive, null);
        sender.SetMode(AudioRoutingMode.PinToClient);

        Assert.Equal(AudioRoutingMode.PinToClient, sender.Mode);
        Assert.True(sender.IsStreaming);
        await WaitUntilAsync(() => receiver.IsGateActive);

        for (byte i = 1; i <= 8; i++)
        {
            mediaSource.PushPatternFrame((byte)(0x60 + i));
        }

        await WaitUntilAsync(() => mediaSink.NonZeroWrittenFrameCount >= 4);
        Assert.True(sender.SentFramesCount >= 8);

        // 実行中に PinToHost へライブ切替すると即座に停止・無音復帰する
        sender.SetMode(AudioRoutingMode.PinToHost);
        Assert.False(sender.IsStreaming);
        await WaitUntilAsync(() => !receiver.IsGateActive);

        mediaSink.ClearRecordedOutput();
        var sentBeforePinToHost = sender.SentFramesCount;
        for (var i = 0; i < 5; i++)
        {
            mediaSource.PushPatternFrame(0x7A);
        }

        await WaitUntilAsync(() => mediaSink.SilenceFrameCount >= 3);
        Assert.Equal(sentBeforePinToHost, sender.SentFramesCount);
        Assert.Equal(0, mediaSink.NonZeroWrittenFrameCount);

        await controlForwardCts.CancelAsync();
        await AwaitIgnoreCancelAsync(controlForwardTask);
    }

    [Fact]
    public async Task PacketDropMidStream_ConcealsLostFramesAndResumesCleanly()
    {
        await using var controlPair = new InMemoryTransportSessionPair(HostId, ClientId, TestSessionId);
        await using var mediaPair = new InMemoryMediaTransportPair();
        await using var mediaSource = new FakeMediaSource();
        await using var mediaSink = new FakeMediaSink();
        var codec = new PcmS16LeCodec();

        // シーケンス番号 4 と 5 を意図的にドロップする
        mediaPair.HostTransport.DropPredicate = header =>
            header.SequenceNumber is 4 or 5;

        await using var sender = new HostAudioSender(
            mediaSource,
            mediaPair.HostTransport,
            controlPair.HostSession,
            codec,
            ClientId,
            TestSessionId);

        await using var receiver = new ClientAudioReceiver(
            mediaPair.ClientTransport,
            mediaSink,
            codec,
            new AudioJitterBuffer(targetBufferFrames: 2, maxBufferFrames: 12),
            playoutInterval: TimeSpan.FromMilliseconds(10),
            inactivitySilenceTimeout: TimeSpan.FromMilliseconds(500));

        await receiver.StartAsync("virtual-mic-1");
        await sender.StartAsync("host-mic-1");

        sender.SetMode(AudioRoutingMode.PinToClient);

        // 1..10 を送信（4, 5 はドロップされ、6..10 で正常復帰する）
        for (byte i = 1; i <= 10; i++)
        {
            mediaSource.PushPatternFrame(i);
        }

        await WaitUntilAsync(() =>
            receiver.ReceivedFramesCount == 8 &&
            receiver.ConcealedFramesCount >= 2 &&
            mediaSink.GetNonZeroWrittenFrames().Any(f => f[0] == 10));

        Assert.Equal(2, mediaPair.HostTransport.DroppedPacketCount);
        Assert.True(receiver.ConcealedFramesCount >= 2);

        var playedPatterns = mediaSink.GetNonZeroWrittenFrames().Select(f => f[0]).ToArray();
        Assert.Contains((byte)1, playedPatterns);
        Assert.Contains((byte)2, playedPatterns);
        Assert.Contains((byte)3, playedPatterns);
        Assert.DoesNotContain((byte)4, playedPatterns);
        Assert.DoesNotContain((byte)5, playedPatterns);
        Assert.Contains((byte)6, playedPatterns);
        Assert.Contains((byte)10, playedPatterns);
    }

    [Fact]
    public async Task OutOfOrderAndNonAudioPackets_ReordersAudioAndIgnoresVideoFrames()
    {
        await using var mediaPair = new InMemoryMediaTransportPair();
        await using var mediaSink = new FakeMediaSink();
        var codec = new PcmS16LeCodec();

        // seq 1 を遅延させて seq 2 より後に到着させる
        mediaPair.HostTransport.DelayPredicate = header => header.SequenceNumber == 1;

        await using var receiver = new ClientAudioReceiver(
            mediaPair.ClientTransport,
            mediaSink,
            codec,
            new AudioJitterBuffer(targetBufferFrames: 2, maxBufferFrames: 12),
            playoutInterval: TimeSpan.FromMilliseconds(10));

        await receiver.StartAsync("virtual-mic-1");

        // 非音声（Video）パケットは無視される
        var videoHeader = new MediaFrameHeader(
            TestSessionId, 2, MediaKind.Video, CodecId.H264, 0, 1, 1000);
        await mediaPair.HostTransport.SendFrameAsync(videoHeader, new byte[ProtocolConstants.DefaultAudioFrameBytes]);

        var frame1 = CreatePatternBytes(0x11);
        var frame2 = CreatePatternBytes(0x22);
        var frame3 = CreatePatternBytes(0x33);

        await mediaPair.HostTransport.SendFrameAsync(
            new MediaFrameHeader(TestSessionId, 1, MediaKind.Audio, CodecId.PcmS16Le, 0, 1, 1000),
            frame1);
        await mediaPair.HostTransport.SendFrameAsync(
            new MediaFrameHeader(TestSessionId, 1, MediaKind.Audio, CodecId.PcmS16Le, 0, 2, 11000),
            frame2);

        // seq 2 到着直後に遅延していた seq 1 をフラッシュ（順序逆転）
        mediaPair.HostTransport.FlushDelayedPackets();

        await mediaPair.HostTransport.SendFrameAsync(
            new MediaFrameHeader(TestSessionId, 1, MediaKind.Audio, CodecId.PcmS16Le, 0, 3, 21000),
            frame3);

        await WaitUntilAsync(() => mediaSink.NonZeroWrittenFrameCount >= 3);

        var playedPatterns = mediaSink.GetNonZeroWrittenFrames().Take(3).Select(f => f[0]).ToArray();
        Assert.Equal([0x11, 0x22, 0x33], playedPatterns);
        Assert.Equal(3, receiver.ReceivedFramesCount);
    }

    [Fact]
    public async Task DisposeAsync_SendsAudioGateFalseAndDisposesMediaDevices()
    {
        await using var controlPair = new InMemoryTransportSessionPair(HostId, ClientId, TestSessionId);
        await using var mediaPair = new InMemoryMediaTransportPair();
        var mediaSource = new FakeMediaSource();
        var mediaSink = new FakeMediaSink();
        var codec = new PcmS16LeCodec();

        var sender = new HostAudioSender(
            mediaSource,
            mediaPair.HostTransport,
            controlPair.HostSession,
            codec,
            ClientId,
            TestSessionId);

        var receiver = new ClientAudioReceiver(
            mediaPair.ClientTransport,
            mediaSink,
            codec);

        await receiver.StartAsync("virtual-mic-1");
        await sender.StartAsync("host-mic-1");
        sender.SetMode(AudioRoutingMode.PinToClient);

        await WaitUntilAsync(() =>
            controlPair.HostSession.GetSentMessages().OfType<AudioGateMessage>().Any(m => m.IsActive));

        await sender.DisposeAsync();
        await receiver.DisposeAsync();

        var sentGates = controlPair.HostSession.GetSentMessages().OfType<AudioGateMessage>().ToArray();
        Assert.Contains(new AudioGateMessage(ClientId, false), sentGates);
        Assert.True(mediaSource.IsDisposed);
        Assert.True(mediaSink.IsDisposed);
        Assert.False(sender.IsStreaming);
        Assert.False(receiver.IsGateActive);
    }

    [Fact]
    public async Task InactivitySilenceTimeout_SwitchesToSilenceWhenPacketsStop_AndResumesCleanly()
    {
        await using var mediaPair = new InMemoryMediaTransportPair();
        await using var mediaSink = new FakeMediaSink();
        var codec = new PcmS16LeCodec();

        await using var receiver = new ClientAudioReceiver(
            mediaPair.ClientTransport,
            mediaSink,
            codec,
            new AudioJitterBuffer(targetBufferFrames: 2, maxBufferFrames: 12),
            playoutInterval: TimeSpan.FromMilliseconds(10),
            inactivitySilenceTimeout: TimeSpan.FromMilliseconds(60));

        await receiver.StartAsync("virtual-mic-1");

        // 最初のバースト（seq 1..4）を送信して実 PCM 再生を確認
        for (uint seq = 1; seq <= 4; seq++)
        {
            await mediaPair.HostTransport.SendFrameAsync(
                new MediaFrameHeader(TestSessionId, 1, MediaKind.Audio, CodecId.PcmS16Le, 0, seq, seq * 10_000L),
                CreatePatternBytes((byte)(0x30 + seq)));
        }

        await WaitUntilAsync(() => mediaSink.NonZeroWrittenFrameCount >= 2);

        // パケット停止 -> inactivitySilenceTimeout (60ms) 経過後に無音出力へ遷移
        await Task.Delay(120);
        mediaSink.ClearRecordedOutput();

        await WaitUntilAsync(() => mediaSink.SilenceFrameCount >= 3);
        Assert.Equal(0, mediaSink.NonZeroWrittenFrameCount);

        // 大きく飛んだシーケンス番号（seq 500..503）で再開してもジッターバッファリセット済みのため即座に再生復帰する
        for (uint seq = 500; seq <= 503; seq++)
        {
            await mediaPair.HostTransport.SendFrameAsync(
                new MediaFrameHeader(TestSessionId, 1, MediaKind.Audio, CodecId.PcmS16Le, 0, seq, seq * 10_000L),
                CreatePatternBytes(0x7B));
        }

        await WaitUntilAsync(() => mediaSink.NonZeroWrittenFrameCount >= 2);
        Assert.All(mediaSink.GetNonZeroWrittenFrames()[0], b => Assert.Equal(0x7B, b));
    }

    [Fact]
    public async Task ControlSessionDisconnect_StopsHostAudioStreamingSafely()
    {
        await using var controlPair = new InMemoryTransportSessionPair(HostId, ClientId, TestSessionId);
        await using var mediaPair = new InMemoryMediaTransportPair();
        await using var mediaSource = new FakeMediaSource();
        var codec = new PcmS16LeCodec();

        await using var sender = new HostAudioSender(
            mediaSource,
            mediaPair.HostTransport,
            controlPair.HostSession,
            codec,
            ClientId,
            TestSessionId);

        await sender.StartAsync("host-mic-1");
        sender.SetMode(AudioRoutingMode.PinToClient);
        Assert.True(sender.IsStreaming);

        mediaSource.PushPatternFrame(0x21);
        await WaitUntilAsync(() => sender.SentFramesCount >= 1);

        controlPair.SimulateDisconnect("Peer lost");

        Assert.False(sender.IsStreaming);
        var sentAfterDisconnect = sender.SentFramesCount;

        for (var i = 0; i < 4; i++)
        {
            mediaSource.PushPatternFrame(0x22);
        }

        await Task.Delay(40);
        Assert.Equal(sentAfterDisconnect, sender.SentFramesCount);
    }

    [Fact]
    public async Task TransientNetworkStallShorterThanInactivityTimeout_ResyncsAndResumesAudioWithoutReconnect()
    {
        await using var mediaPair = new InMemoryMediaTransportPair();
        await using var mediaSink = new FakeMediaSink();
        var codec = new PcmS16LeCodec();

        // inactivitySilenceTimeout(500ms) より短い 120ms 遅延を発生させても、
        // ジッターバッファが永久無音ロックに陥らず再同期して音声復帰することを検証する。
        await using var receiver = new ClientAudioReceiver(
            mediaPair.ClientTransport,
            mediaSink,
            codec,
            new AudioJitterBuffer(targetBufferFrames: 2, maxBufferFrames: 12),
            playoutInterval: TimeSpan.FromMilliseconds(10),
            inactivitySilenceTimeout: TimeSpan.FromMilliseconds(500));

        await receiver.StartAsync("virtual-mic-1");

        for (uint seq = 1; seq <= 4; seq++)
        {
            await mediaPair.HostTransport.SendFrameAsync(
                new MediaFrameHeader(TestSessionId, 1, MediaKind.Audio, CodecId.PcmS16Le, 0, seq, seq * 10_000L),
                CreatePatternBytes(0x21));
        }

        await WaitUntilAsync(() => mediaSink.NonZeroWrittenFrameCount >= 3);

        // 120ms 無送信（inactivitySilenceTimeout 未満だがプレイアウトは何度も空アンダーランする）
        await Task.Delay(120);
        mediaSink.ClearRecordedOutput();

        // 元の連番の続き（seq 5..12）を 10ms 間隔で送出しても全フレーム破棄にならず再生復帰する
        for (uint seq = 5; seq <= 12; seq++)
        {
            await mediaPair.HostTransport.SendFrameAsync(
                new MediaFrameHeader(TestSessionId, 1, MediaKind.Audio, CodecId.PcmS16Le, 0, seq, seq * 10_000L),
                CreatePatternBytes(0x5A));
            await Task.Delay(10);
        }

        await WaitUntilAsync(() => mediaSink.NonZeroWrittenFrameCount >= 4);
        Assert.True(receiver.ResyncCount >= 1);
        Assert.All(mediaSink.GetNonZeroWrittenFrames()[0], b => Assert.Equal(0x5A, b));
    }

    [Fact]
    public async Task TransientSinkWriteException_DoesNotKillPlayoutLoop()
    {
        await using var mediaPair = new InMemoryMediaTransportPair();
        await using var flakySink = new FlakyMediaSink(failWriteFrameCount: 2);
        var codec = new PcmS16LeCodec();

        await using var receiver = new ClientAudioReceiver(
            mediaPair.ClientTransport,
            flakySink,
            codec,
            new AudioJitterBuffer(targetBufferFrames: 2, maxBufferFrames: 12),
            playoutInterval: TimeSpan.FromMilliseconds(10),
            inactivitySilenceTimeout: TimeSpan.FromMilliseconds(500));

        await receiver.StartAsync("virtual-mic-1");

        for (uint seq = 1; seq <= 8; seq++)
        {
            await mediaPair.HostTransport.SendFrameAsync(
                new MediaFrameHeader(TestSessionId, 1, MediaKind.Audio, CodecId.PcmS16Le, 0, seq, seq * 10_000L),
                CreatePatternBytes(0x63));
        }

        await WaitUntilAsync(() => flakySink.SuccessfulFrameCount >= 4);
        Assert.Equal(2, receiver.SinkErrorCount);
    }

    private sealed class FlakyMediaSink : Core.Abstractions.IMediaSink
    {
        private int _remainingFailures;
        private int _successfulFrameCount;

        public FlakyMediaSink(int failWriteFrameCount)
        {
            _remainingFailures = failWriteFrameCount;
        }

        public int SuccessfulFrameCount => Volatile.Read(ref _successfulFrameCount);

        public Core.Abstractions.MediaFormat Format { get; } = new(
            MediaKind.Audio,
            CodecId.PcmS16Le,
            ProtocolConstants.DefaultAudioSampleRate,
            ProtocolConstants.DefaultAudioChannels,
            ProtocolConstants.DefaultAudioBitsPerSample);

        public Task OpenAsync(string deviceId, CancellationToken cancellationToken) => Task.CompletedTask;

        public void WriteFrame(ReadOnlySpan<byte> payload)
        {
            if (Interlocked.Decrement(ref _remainingFailures) >= 0)
            {
                throw new InvalidOperationException("Simulated transient WASAPI device error.");
            }

            if (payload.IndexOfAnyExcept((byte)0) >= 0)
            {
                Interlocked.Increment(ref _successfulFrameCount);
            }
        }

        public void WriteSilence(int frameCount)
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task ForwardControlMessagesAsync(
        InMemoryTransportSession clientSession,
        ClientAudioReceiver receiver,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var message in clientSession.ReceiveAsync(cancellationToken).ConfigureAwait(false))
            {
                await receiver.HandleControlMessageAsync(message, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private static byte[] CreatePatternBytes(byte value)
    {
        var bytes = new byte[ProtocolConstants.DefaultAudioFrameBytes];
        Array.Fill(bytes, value);
        return bytes;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"Condition was not met within {timeoutMs} ms.");
            }

            await Task.Delay(10);
        }
    }

    private static async Task AwaitIgnoreCancelAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
    }
}
