using InputDeviceSharing.Core.Abstractions;

namespace InputDeviceSharing.Platform.Windows.Input;

/// <summary>
/// リモート操作中の基準座標（実 OS カーソル位置またはアンカー位置）からの相対マウス移動量 (dx, dy) を計算する。
/// dx == 0 かつ dy == 0 の合成スナップイベントおよび SetCursorPos 競合由来の異常スパイクを除外する。
/// </summary>
public static class AnchorDeltaCalculator
{
    /// <summary>
    /// 1 回のマウス移動イベントとして物理的に妥当な最大移動量（ピクセル）。
    /// これを超えるジャンプは SetCursorPos 競合等の合成ワープとみなして破棄する。
    /// </summary>
    public const int DefaultMaxSingleStepDelta = 600;

    public static bool TryCalculateDelta(
        int currentX,
        int currentY,
        int anchorX,
        int anchorY,
        out int deltaX,
        out int deltaY,
        int maxSingleStepDelta = DefaultMaxSingleStepDelta)
    {
        deltaX = currentX - anchorX;
        deltaY = currentY - anchorY;

        if (deltaX == 0 && deltaY == 0)
        {
            return false;
        }

        if (maxSingleStepDelta > 0 &&
            (Math.Abs(deltaX) > maxSingleStepDelta || Math.Abs(deltaY) > maxSingleStepDelta))
        {
            deltaX = 0;
            deltaY = 0;
            return false;
        }

        return true;
    }

    public static bool TryCalculateDelta(
        PointInt currentPosition,
        PointInt anchorPosition,
        out int deltaX,
        out int deltaY,
        int maxSingleStepDelta = DefaultMaxSingleStepDelta)
        => TryCalculateDelta(
            currentPosition.X,
            currentPosition.Y,
            anchorPosition.X,
            anchorPosition.Y,
            out deltaX,
            out deltaY,
            maxSingleStepDelta);
}
