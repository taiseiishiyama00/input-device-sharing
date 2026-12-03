using InputDeviceSharing.Platform.Windows.Input;

namespace InputDeviceSharing.Platform.Windows.Tests;

public sealed class VirtualDesktopCoordinateMapperTests
{
    [Fact]
    public void MapToAbsolute_SingleMonitor_MapsCornersAndCenter()
    {
        Assert.Equal(
            (0, 0),
            VirtualDesktopCoordinateMapper.MapToAbsolute(0, 0, 0, 0, 1920, 1080));

        Assert.Equal(
            (65535, 65535),
            VirtualDesktopCoordinateMapper.MapToAbsolute(1919, 1079, 0, 0, 1920, 1080));

        (int midX, int midY) = VirtualDesktopCoordinateMapper.MapToAbsolute(960, 540, 0, 0, 1920, 1080);
        Assert.InRange(midX, 32700, 32850);
        Assert.InRange(midY, 32700, 32850);
    }

    [Fact]
    public void MapToAbsolute_MultiMonitorWithNegativeOrigin_MapsToFullNormalizedRange()
    {
        // 左モニター [-1920, 0) x [-200, 880) + プライマリ [0, 1920) x [0, 1080)
        // 仮想デスクトップ: left=-1920, top=-200, width=3840, height=1280
        Assert.Equal(
            (0, 0),
            VirtualDesktopCoordinateMapper.MapToAbsolute(-1920, -200, -1920, -200, 3840, 1280));

        Assert.Equal(
            (65535, 65535),
            VirtualDesktopCoordinateMapper.MapToAbsolute(1919, 1079, -1920, -200, 3840, 1280));

        // プライマリ左上 (0, 0) は仮想デスクトップ中央付近 (X≈50%, Y=200/1279≈15.6%)
        (int originX, int originY) = VirtualDesktopCoordinateMapper.MapToAbsolute(0, 0, -1920, -200, 3840, 1280);
        Assert.InRange(originX, 32700, 32850);
        Assert.InRange(originY, 10200, 10300);
    }

    [Fact]
    public void MapToAbsolute_OutOfBounds_ClampsToValidRange()
    {
        Assert.Equal(
            (0, 0),
            VirtualDesktopCoordinateMapper.MapToAbsolute(-5000, -5000, -1920, 0, 3840, 1080));

        Assert.Equal(
            (65535, 65535),
            VirtualDesktopCoordinateMapper.MapToAbsolute(9999, 9999, -1920, 0, 3840, 1080));
    }

    [Theory]
    [InlineData(0, 1080)]
    [InlineData(-1, 1080)]
    [InlineData(1920, 0)]
    [InlineData(1920, -10)]
    public void MapToAbsolute_NonPositiveDimensions_ThrowsArgumentOutOfRange(int width, int height)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VirtualDesktopCoordinateMapper.MapToAbsolute(0, 0, 0, 0, width, height));
    }
}
