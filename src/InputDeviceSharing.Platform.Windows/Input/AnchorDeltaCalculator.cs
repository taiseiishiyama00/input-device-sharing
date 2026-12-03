using InputDeviceSharing.Core.Abstractions;

namespace InputDeviceSharing.Platform.Windows.Input;

/// <summary>
/// リモート操作中のアンカー座標からの相対マウス移動量 (dx, dy) を計算する。
/// dx == 0 かつ dy == 0 の合成スナップイベントをフィルタする。
/// </summary>
public static class AnchorDeltaCalculator
{
    public static bool TryCalculateDelta(
        int currentX,
        int currentY,
        int anchorX,
        int anchorY,
        out int deltaX,
        out int deltaY)
    {
        deltaX = currentX - anchorX;
        deltaY = currentY - anchorY;
        return deltaX != 0 || deltaY != 0;
    }

    public static bool TryCalculateDelta(
        PointInt currentPosition,
        PointInt anchorPosition,
        out int deltaX,
        out int deltaY)
        => TryCalculateDelta(
            currentPosition.X,
            currentPosition.Y,
            anchorPosition.X,
            anchorPosition.Y,
            out deltaX,
            out deltaY);
}
