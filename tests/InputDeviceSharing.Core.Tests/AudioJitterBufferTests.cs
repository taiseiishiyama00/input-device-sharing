using InputDeviceSharing.Core.Audio;

namespace InputDeviceSharing.Core.Tests;

public sealed class AudioJitterBufferTests
{
    private const int TestFrameBytes = 16;

    [Fact]
    public void PopNextFrame_BeforeTargetBufferReached_OutputsPrimingSilence()
    {
        var buffer = new AudioJitterBuffer(frameBytes: TestFrameBytes, targetBufferFrames: 2, maxBufferFrames: 6);
        var output = CreateFilled(0xFF);

        // 0 フレーム時
        Assert.Equal(AudioPopResult.PrimingSilence, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0, b));

        // 1 フレームのみ（target=2 未満）
        buffer.Push(1, CreateFilled(0x11));
        Assert.Equal(1, buffer.BufferedFrames);

        Array.Fill(output, (byte)0xFF);
        Assert.Equal(AudioPopResult.PrimingSilence, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0, b));
        Assert.Equal(0, buffer.ConcealedFramesCount);
    }

    [Fact]
    public void PopNextFrame_InOrderPlayout_ReturnsFramesInSequence()
    {
        var buffer = new AudioJitterBuffer(frameBytes: TestFrameBytes, targetBufferFrames: 2, maxBufferFrames: 6);
        var output = new byte[TestFrameBytes];

        buffer.Push(10, CreateFilled(0x10));
        buffer.Push(11, CreateFilled(0x11));
        buffer.Push(12, CreateFilled(0x12));

        Assert.Equal(3, buffer.BufferedFrames);

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0x10, b));

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0x11, b));

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0x12, b));

        Assert.Equal(0, buffer.BufferedFrames);
        Assert.Equal(0, buffer.ConcealedFramesCount);
    }

    [Fact]
    public void Push_OutOfOrderFrames_ReordersCleanlyOnPlayout()
    {
        var buffer = new AudioJitterBuffer(frameBytes: TestFrameBytes, targetBufferFrames: 2, maxBufferFrames: 6);
        var output = new byte[TestFrameBytes];

        buffer.Push(2, CreateFilled(0x22));
        buffer.Push(1, CreateFilled(0x11));
        buffer.Push(4, CreateFilled(0x44));
        buffer.Push(3, CreateFilled(0x33));

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0x11, b));

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0x22, b));

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0x33, b));

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0x44, b));
    }

    [Fact]
    public void Push_DuplicatesAndLateFrames_AreIgnored()
    {
        var buffer = new AudioJitterBuffer(frameBytes: TestFrameBytes, targetBufferFrames: 2, maxBufferFrames: 6);
        var output = new byte[TestFrameBytes];

        buffer.Push(5, CreateFilled(0x55));
        buffer.Push(5, CreateFilled(0x99)); // duplicate ignored
        buffer.Push(6, CreateFilled(0x66));

        Assert.Equal(2, buffer.BufferedFrames);
        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0x55, b));

        // seq 4, 5 are behind _nextExpectedSeq (6) -> ignored
        buffer.Push(4, CreateFilled(0x44));
        buffer.Push(5, CreateFilled(0x50));
        Assert.Equal(1, buffer.BufferedFrames);

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0x66, b));
    }

    [Fact]
    public void PopNextFrame_MissingSequence_ConcealsWithZerosAndResumesCleanly()
    {
        var buffer = new AudioJitterBuffer(frameBytes: TestFrameBytes, targetBufferFrames: 2, maxBufferFrames: 6);
        var output = new byte[TestFrameBytes];

        buffer.Push(1, CreateFilled(0x01));
        buffer.Push(2, CreateFilled(0x02));
        // seq 3 is missing (packet loss)
        buffer.Push(4, CreateFilled(0x04));

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0x01, b));

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0x02, b));

        Array.Fill(output, (byte)0xEE);
        Assert.Equal(AudioPopResult.ConcealedPacketLoss, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0, b));
        Assert.Equal(1, buffer.ConcealedFramesCount);

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0x04, b));
        Assert.Equal(1, buffer.ConcealedFramesCount);
    }

    [Fact]
    public void Push_ExceedingMaxBufferFrames_TrimsOldestDownToTargetBuffer()
    {
        var buffer = new AudioJitterBuffer(frameBytes: TestFrameBytes, targetBufferFrames: 2, maxBufferFrames: 4);
        var output = new byte[TestFrameBytes];

        // 1..5 を連続投入 -> max(4) 超過で古い 1, 2, 3 が破棄され 4, 5 が残る
        for (uint seq = 1; seq <= 5; seq++)
        {
            buffer.Push(seq, CreateFilled((byte)seq));
        }

        Assert.Equal(2, buffer.BufferedFrames);
        Assert.Equal(3, buffer.DroppedOverflowFramesCount);

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(4, b));

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(5, b));
        Assert.Equal(0, buffer.ConcealedFramesCount);
    }

    [Fact]
    public void Push_ExceedingMaxBufferFramesAfterPrimed_AdvancesNextExpectedSeqWithoutFalseConcealment()
    {
        var buffer = new AudioJitterBuffer(frameBytes: TestFrameBytes, targetBufferFrames: 2, maxBufferFrames: 4);
        var output = new byte[TestFrameBytes];

        buffer.Push(1, CreateFilled(1));
        buffer.Push(2, CreateFilled(2));
        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output)); // primes and pops 1 -> nextExpected=2

        // 3, 4, 5, 6 を投入 -> {2,3,4,5,6} で max(4) 超過 -> {5,6} へトリムし nextExpected=5 へ進める
        buffer.Push(3, CreateFilled(3));
        buffer.Push(4, CreateFilled(4));
        buffer.Push(5, CreateFilled(5));
        buffer.Push(6, CreateFilled(6));

        Assert.Equal(2, buffer.BufferedFrames);
        Assert.Equal(3, buffer.DroppedOverflowFramesCount);

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(5, b));

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(6, b));
        Assert.Equal(0, buffer.ConcealedFramesCount);
    }

    [Fact]
    public void SequenceNumberWrapAround_HandlesUintMaxToZeroCleanly()
    {
        var buffer = new AudioJitterBuffer(frameBytes: TestFrameBytes, targetBufferFrames: 2, maxBufferFrames: 6);
        var output = new byte[TestFrameBytes];

        buffer.Push(uint.MaxValue, CreateFilled(0xFE));
        buffer.Push(0, CreateFilled(0x01));
        buffer.Push(1, CreateFilled(0x02));

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0xFE, b));

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0x01, b));

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0x02, b));
    }

    [Fact]
    public void Reset_ClearsBufferedFramesAndRestoresPrimingState()
    {
        var buffer = new AudioJitterBuffer(frameBytes: TestFrameBytes, targetBufferFrames: 2, maxBufferFrames: 6);
        var output = new byte[TestFrameBytes];

        buffer.Push(1, CreateFilled(0x11));
        buffer.Push(2, CreateFilled(0x22));
        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));

        buffer.Reset();

        Assert.Equal(0, buffer.BufferedFrames);

        // リセット後は再びプライミング状態へ戻る
        buffer.Push(100, CreateFilled(0x77));
        Array.Fill(output, (byte)0xFF);
        Assert.Equal(AudioPopResult.PrimingSilence, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0, b));

        buffer.Push(101, CreateFilled(0x88));
        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0x77, b));
    }

    [Fact]
    public void InvalidArguments_ThrowExpectedExceptions()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioJitterBuffer(frameBytes: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioJitterBuffer(targetBufferFrames: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioJitterBuffer(targetBufferFrames: 5, maxBufferFrames: 4));

        var buffer = new AudioJitterBuffer(frameBytes: TestFrameBytes);
        Assert.Throws<ArgumentException>(() => buffer.Push(1, new byte[TestFrameBytes - 1]));
        Assert.Throws<ArgumentException>(() => buffer.PopNextFrame(new byte[TestFrameBytes - 1]));
    }

    [Fact]
    public void PopNextFrame_ConsecutiveEmptyUnderruns_ResyncsInsteadOfPermanentSilenceLock()
    {
        var buffer = new AudioJitterBuffer(frameBytes: TestFrameBytes, targetBufferFrames: 2, maxBufferFrames: 6);
        var output = new byte[TestFrameBytes];

        // 初期プライミングして seq 10, 11 を再生 -> nextExpected=12, バッファ空
        buffer.Push(10, CreateFilled(0x10));
        buffer.Push(11, CreateFilled(0x11));
        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.Equal(0, buffer.BufferedFrames);

        // ネットワーク遅延で 5 フレーム分空のまま消費される（従来は nextExpected=17 まで進んでしまい以降永久破棄）
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(AudioPopResult.ConcealedPacketLoss, buffer.PopNextFrame(output));
        }

        // 3 回連続空アンダーランで再プライミングへ戻るため、4 回目以降は PrimingSilence になる
        Assert.Equal(AudioPopResult.PrimingSilence, buffer.PopNextFrame(output));
        Assert.True(buffer.ResyncCount >= 1);

        // 遅れていた seq 12, 13 が到着しても破棄されず正常に再生復帰する
        buffer.Push(12, CreateFilled(0x12));
        buffer.Push(13, CreateFilled(0x13));

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0x12, b));

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0x13, b));
    }

    [Fact]
    public void Push_ConsecutiveLateDropsWhileEmpty_ResyncsToIncomingSequenceStream()
    {
        var buffer = new AudioJitterBuffer(
            frameBytes: TestFrameBytes,
            targetBufferFrames: 2,
            maxBufferFrames: 6,
            maxConsecutiveEmptyUnderruns: 10,
            lateDropResyncThreshold: 3);
        var output = new byte[TestFrameBytes];

        // seq 100, 101 でプライミングして両方消費 -> nextExpected=102, バッファ空
        buffer.Push(100, CreateFilled(0x64));
        buffer.Push(101, CreateFilled(0x65));
        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));

        // 2 回空アンダーランして nextExpected=104 へ先行した状態を模擬
        Assert.Equal(AudioPopResult.ConcealedPacketLoss, buffer.PopNextFrame(output));
        Assert.Equal(AudioPopResult.ConcealedPacketLoss, buffer.PopNextFrame(output));

        // 遅れている seq 101, 102, 103, 104 が到着 -> 3 回目の遅着で再同期され 103, 104 が取り込まれる
        buffer.Push(101, CreateFilled(0x11));
        buffer.Push(102, CreateFilled(0x22));
        buffer.Push(103, CreateFilled(0x33));
        buffer.Push(104, CreateFilled(0x44));

        Assert.True(buffer.ResyncCount >= 1);
        Assert.Equal(2, buffer.BufferedFrames);

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0x33, b));

        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0x44, b));
    }

    [Fact]
    public void Push_LargeForwardSequenceJump_FastForwardsNextExpectedSeqWithoutLongSilence()
    {
        var buffer = new AudioJitterBuffer(frameBytes: TestFrameBytes, targetBufferFrames: 2, maxBufferFrames: 6);
        var output = new byte[TestFrameBytes];

        buffer.Push(1, CreateFilled(0x01));
        buffer.Push(2, CreateFilled(0x02));
        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));

        // 大幅欠損で seq 500 へジャンプしても即座に追従して再生できる
        buffer.Push(500, CreateFilled(0x7A));
        Assert.Equal(AudioPopResult.Frame, buffer.PopNextFrame(output));
        Assert.All(output, b => Assert.Equal(0x7A, b));
        Assert.True(buffer.ResyncCount >= 1);
    }

    private static byte[] CreateFilled(byte value)
    {
        var bytes = new byte[TestFrameBytes];
        Array.Fill(bytes, value);
        return bytes;
    }
}
