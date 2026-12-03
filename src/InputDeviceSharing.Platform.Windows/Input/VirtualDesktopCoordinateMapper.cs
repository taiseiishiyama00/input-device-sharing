namespace InputDeviceSharing.Platform.Windows.Input;

/// <summary>
/// 仮想デスクトップ上の物理ピクセル座標を <c>SendInput</c> の
/// <c>MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK</c> 正規化座標 [0, 65535] へ変換する。
/// 負の原点を持つマルチモニター構成に対応する。
/// </summary>
public static class VirtualDesktopCoordinateMapper
{
    public const int MaxNormalizedCoordinate = 65535;

    public static (int NormalizedX, int NormalizedY) MapToAbsolute(
        int x,
        int y,
        int virtualLeft,
        int virtualTop,
        int virtualWidth,
        int virtualHeight)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(virtualWidth, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(virtualHeight, 0);

        int normalizedX = MapAxis(x, virtualLeft, virtualWidth);
        int normalizedY = MapAxis(y, virtualTop, virtualHeight);
        return (normalizedX, normalizedY);
    }

    private static int MapAxis(int value, int origin, int length)
    {
        if (length == 1)
        {
            return 0;
        }

        double scaled = (double)(value - origin) * MaxNormalizedCoordinate / (length - 1);
        int rounded = (int)Math.Round(scaled, MidpointRounding.AwayFromZero);
        return Math.Clamp(rounded, 0, MaxNormalizedCoordinate);
    }
}
