using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Platform.Windows.Clipboard;
using InputDeviceSharing.Platform.Windows.Native;

namespace InputDeviceSharing.Platform.Windows.Tests;

/// <summary>
/// <see cref="Win32ClipboardProvider"/> の実 Win32 メッセージ専用ウィンドウ（<c>HWND_MESSAGE</c>）と
/// <c>AddClipboardFormatListener</c> のライフサイクルを検証するライブテスト。
/// ユーザーのライブクリップボード内容は一切上書きしない。
/// </summary>
public sealed class Win32ClipboardProviderLiveTests
{
    [Fact]
    public void StartStopRestartAndDispose_RepeatedCycles_CompletesCleanlyWithoutHang()
    {
        uint sequenceBefore = ClipboardNativeMethods.GetClipboardSequenceNumber();

        using var provider = new Win32ClipboardProvider();
        Assert.False(provider.IsRunning);

        // 1 回目の Start -> 冪等な Start -> Stop -> 冪等な Stop
        provider.Start();
        Assert.True(provider.IsRunning);

        provider.Start();
        Assert.True(provider.IsRunning);

        provider.Stop();
        Assert.False(provider.IsRunning);

        provider.Stop();
        Assert.False(provider.IsRunning);

        // 2 回目の再起動 -> Dispose -> 冪等な Dispose
        provider.Start();
        Assert.True(provider.IsRunning);

        provider.Dispose();
        Assert.False(provider.IsRunning);

        provider.Dispose();
        Assert.False(provider.IsRunning);

        // ライブクリップボードを書き換えていないことを確認
        Assert.Equal(sequenceBefore, ClipboardNativeMethods.GetClipboardSequenceNumber());
    }

    [Fact]
    public async Task GetContentAsync_ReadOnlyWhileStartedAndStopped_DoesNotModifyClipboard()
    {
        uint sequenceBefore = ClipboardNativeMethods.GetClipboardSequenceNumber();

        using var provider = new Win32ClipboardProvider();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // 停止中でも読み取り専用呼び出しがハングせず完了すること
        _ = await provider.GetContentAsync(cts.Token);

        provider.Start();
        Assert.True(provider.IsRunning);

        // 監視スレッド稼働中でも読み取り専用呼び出しがハングせず完了すること
        _ = await provider.GetContentAsync(cts.Token);

        provider.Stop();
        Assert.False(provider.IsRunning);

        Assert.Equal(sequenceBefore, ClipboardNativeMethods.GetClipboardSequenceNumber());
    }

    [Fact]
    public async Task LifecycleGuards_RejectInvalidArgumentsStoppedSetAndPostDisposeCalls()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Win32ClipboardProvider(maxRawBytes: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Win32ClipboardProvider(maxRawBytes: -1));

        var provider = new Win32ClipboardProvider();
        var samplePayload = new ClipboardPayload(ClipboardContentKind.Text, "hello"u8.ToArray(), "dummy");

        // 未起動状態での SetContentAsync はライブクリップボードを触らず InvalidOperationException
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.SetContentAsync(samplePayload));

        provider.Dispose();

        Assert.Throws<ObjectDisposedException>(() => provider.Start());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => provider.GetContentAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => provider.SetContentAsync(samplePayload));
    }
}
