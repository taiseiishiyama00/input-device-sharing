using InputDeviceSharing.Transport;

namespace InputDeviceSharing.Transport.Tests;

public sealed class UdpReplayWindowTests
{
    [Fact]
    public void SequentialPackets_AreAccepted_AndDuplicatesRejected()
    {
        var window = new UdpReplayWindow();

        for (uint seq = 0; seq < 200; seq++)
        {
            Assert.True(window.CanAccept(seq));
            Assert.True(window.TryRecord(seq));
            Assert.False(window.CanAccept(seq));
            Assert.False(window.TryRecord(seq));
        }
    }

    [Fact]
    public void CanAccept_DoesNotMutateWindowState()
    {
        var window = new UdpReplayWindow();

        // 初期状態: 何度 CanAccept を呼んでも未初期化のまま
        Assert.True(window.CanAccept(10));
        Assert.True(window.CanAccept(10));
        Assert.True(window.CanAccept(0));

        // 100 を記録したあと、より大きい番号を CanAccept してもウィンドウは進まない
        Assert.True(window.TryRecord(100));
        Assert.True(window.CanAccept(500));
        Assert.True(window.CanAccept(500));

        // もし 500 でウィンドウが進んでいれば 50 は拒否されるはずだが、未変更なので受理可能のまま
        Assert.True(window.CanAccept(50));
        Assert.True(window.CanAccept(50));
        Assert.True(window.TryRecord(50));

        // TryRecord 後は重複として拒否される
        Assert.False(window.CanAccept(50));
        Assert.False(window.TryRecord(50));
    }

    [Fact]
    public void OutOfOrderWithin64Window_AcceptedOnce_AndOlderThan63Rejected()
    {
        var window = new UdpReplayWindow();

        // highest = 100 → 許容下限は 100 - 63 = 37
        Assert.True(window.TryRecord(100));

        // 下限より古い 36, 0 は拒否
        Assert.False(window.CanAccept(36));
        Assert.False(window.TryRecord(36));
        Assert.False(window.CanAccept(0));
        Assert.False(window.TryRecord(0));

        // 下限ちょうど 37 と途中 70, 99 は一度だけ受理
        Assert.True(window.CanAccept(37));
        Assert.True(window.TryRecord(37));
        Assert.False(window.CanAccept(37));
        Assert.False(window.TryRecord(37));

        Assert.True(window.TryRecord(70));
        Assert.False(window.TryRecord(70));

        Assert.True(window.TryRecord(99));
        Assert.False(window.TryRecord(99));

        // highest 自身の重複も拒否
        Assert.False(window.TryRecord(100));
    }

    [Fact]
    public void ForwardJumpBy63_PreservesOldestBit_AndJumpBy64OrMore_ClearsPreviousWindow()
    {
        var window63 = new UdpReplayWindow();
        Assert.True(window63.TryRecord(10));
        // 10 -> 73 (diff = 63): 10 はちょうど bit 63 に残るため重複拒否、11 は未受信なので受理
        Assert.True(window63.TryRecord(73));
        Assert.False(window63.CanAccept(10));
        Assert.False(window63.TryRecord(10));
        Assert.True(window63.CanAccept(11));
        Assert.True(window63.TryRecord(11));

        var window64 = new UdpReplayWindow();
        Assert.True(window64.TryRecord(10));
        // 10 -> 74 (diff = 64): 10 はウィンドウ外となり拒否、11 は新ウィンドウ内(74-63=11)で受理
        Assert.True(window64.TryRecord(74));
        Assert.False(window64.CanAccept(10));
        Assert.False(window64.TryRecord(10));
        Assert.True(window64.CanAccept(11));
        Assert.True(window64.TryRecord(11));

        var windowHuge = new UdpReplayWindow();
        Assert.True(windowHuge.TryRecord(5));
        Assert.True(windowHuge.TryRecord(10_000));
        Assert.False(windowHuge.TryRecord(5));
        Assert.False(windowHuge.TryRecord(9_936));
        Assert.True(windowHuge.TryRecord(9_937));
        Assert.False(windowHuge.TryRecord(9_937));
    }

    [Fact]
    public void TryRecord_IsThreadSafeUnderConcurrentDuplicates()
    {
        var window = new UdpReplayWindow();
        const uint sequenceCount = 50;
        var acceptedCounts = new int[sequenceCount];

        Parallel.For(0, 8, _ =>
        {
            for (uint seq = 1; seq <= sequenceCount; seq++)
            {
                if (window.TryRecord(seq))
                {
                    Interlocked.Increment(ref acceptedCounts[seq - 1]);
                }
            }
        });

        for (var i = 0; i < sequenceCount; i++)
        {
            Assert.Equal(1, acceptedCounts[i]);
        }
    }
}
