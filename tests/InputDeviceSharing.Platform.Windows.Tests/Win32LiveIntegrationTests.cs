using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Platform.Windows.Display;
using InputDeviceSharing.Platform.Windows.Input;

namespace InputDeviceSharing.Platform.Windows.Tests;

/// <summary>
/// 実 Windows API（低レベルフック・ソフトウェアカーソルレイヤードウィンドウ・SendInput）の
/// ライフサイクルおよび動作を検証するライブ結合テスト。
/// </summary>
public sealed class Win32LiveIntegrationTests
{
    [Fact]
    public void Win32InputHook_StartSuppressUnsuppressAndDispose_CompletesCleanlyWithoutLockout()
    {
        using var hook = new Win32InputHook();

        hook.Start();
        hook.SetSuppressLocalInput(true, new PointInt(400, 300));
        hook.SetSuppressLocalInput(false);
        hook.Stop();
    }

    [Fact]
    public void SoftwareCursorOverlay_AlwaysOn_CreatesMovesHidesAndDisposesLayeredWindowCleanly()
    {
        using var overlay = new SoftwareCursorOverlay(SoftwareCursorMode.AlwaysOn);

        Assert.True(overlay.IsActiveForCurrentEnvironment);

        overlay.ShowAt(120, 140);
        Assert.True(overlay.IsWindowCreated);

        overlay.ShowAt(350, 260);
        overlay.Hide();

        overlay.Dispose();
        Assert.False(overlay.IsWindowCreated);
    }

    [Fact]
    public void SoftwareCursorOverlay_ModeEvaluation_RespectsOffAndAlwaysOn()
    {
        Assert.False(SoftwareCursorOverlay.ShouldDrawForCurrentEnvironment(SoftwareCursorMode.Off));
        Assert.True(SoftwareCursorOverlay.ShouldDrawForCurrentEnvironment(SoftwareCursorMode.AlwaysOn));

        // Auto モードは RDP 環境またはハードウェアカーソル非表示環境で true になる
        bool autoResult = SoftwareCursorOverlay.ShouldDrawForCurrentEnvironment(SoftwareCursorMode.Auto);
        if (SoftwareCursorOverlay.IsRemoteSession() || !SoftwareCursorOverlay.IsHardwareCursorVisible())
        {
            Assert.True(autoResult);
        }
    }

    [Fact]
    public void Win32InputInjector_InjectMouseMoveAbsolute_ExecutesAndTracksCount()
    {
        var topology = new Win32DisplayTopologyProvider();
        var originalPos = topology.GetCursorPosition();
        var injector = new Win32InputInjector();

        injector.InjectMouseMoveAbsolute(originalPos.X, originalPos.Y);

        Assert.Equal(1, injector.InjectedMouseMoveCount);
    }
}
