using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Platform.Windows.Input;

namespace InputDeviceSharing.Platform.Windows.Tests;

public sealed class AnchorDeltaCalculatorTests
{
    [Fact]
    public void TryCalculateDelta_PositiveMovement_ReturnsTrueAndDelta()
    {
        bool moved = AnchorDeltaCalculator.TryCalculateDelta(
            currentX: 975,
            currentY: 560,
            anchorX: 960,
            anchorY: 540,
            out int dx,
            out int dy);

        Assert.True(moved);
        Assert.Equal(15, dx);
        Assert.Equal(20, dy);
    }

    [Fact]
    public void TryCalculateDelta_NegativeMovement_ReturnsTrueAndNegativeDelta()
    {
        bool moved = AnchorDeltaCalculator.TryCalculateDelta(
            new PointInt(940, 515),
            new PointInt(960, 540),
            out int dx,
            out int dy);

        Assert.True(moved);
        Assert.Equal(-20, dx);
        Assert.Equal(-25, dy);
    }

    [Fact]
    public void TryCalculateDelta_AtAnchor_FiltersZeroDelta()
    {
        bool moved = AnchorDeltaCalculator.TryCalculateDelta(
            currentX: 960,
            currentY: 540,
            anchorX: 960,
            anchorY: 540,
            out int dx,
            out int dy);

        Assert.False(moved);
        Assert.Equal(0, dx);
        Assert.Equal(0, dy);
    }

    [Theory]
    [InlineData(-950, -210, -960, -200, 10, -10)]
    [InlineData(101, 200, 100, 200, 1, 0)]
    [InlineData(100, 199, 100, 200, 0, -1)]
    public void TryCalculateDelta_SingleAxisAndNegativeAnchor_ComputesAccurately(
        int currentX,
        int currentY,
        int anchorX,
        int anchorY,
        int expectedDx,
        int expectedDy)
    {
        bool moved = AnchorDeltaCalculator.TryCalculateDelta(
            currentX,
            currentY,
            anchorX,
            anchorY,
            out int dx,
            out int dy);

        Assert.True(moved);
        Assert.Equal(expectedDx, dx);
        Assert.Equal(expectedDy, dy);
    }

    [Theory]
    [InlineData(1919, 540, 960, 540)]
    [InlineData(0, 540, 960, 540)]
    [InlineData(960, 1800, 960, 540)]
    public void TryCalculateDelta_AbnormallyLargeWarpSpike_IsRejected(
        int currentX,
        int currentY,
        int anchorX,
        int anchorY)
    {
        bool moved = AnchorDeltaCalculator.TryCalculateDelta(
            currentX,
            currentY,
            anchorX,
            anchorY,
            out int dx,
            out int dy);

        Assert.False(moved);
        Assert.Equal(0, dx);
        Assert.Equal(0, dy);
    }
}
