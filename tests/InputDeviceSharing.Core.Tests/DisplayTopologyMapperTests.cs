using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Core.Topology;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Core.Tests;

public sealed class DisplayTopologyMapperTests
{
    private static readonly IReadOnlyList<MonitorRect> SingleFullHd =
    [
        new MonitorRect(Left: 0, Top: 0, Right: 1920, Bottom: 1080, IsPrimary: true),
    ];

    private static readonly IReadOnlyList<MonitorRect> DualUnevenNegativeLeft =
    [
        new MonitorRect(Left: -1920, Top: 0, Right: 0, Bottom: 1080, IsPrimary: false),
        new MonitorRect(Left: 0, Top: 200, Right: 2560, Bottom: 1640, IsPrimary: true),
    ];

    [Theory]
    [InlineData(ScreenEdge.Left, ScreenEdge.Right)]
    [InlineData(ScreenEdge.Right, ScreenEdge.Left)]
    [InlineData(ScreenEdge.Top, ScreenEdge.Bottom)]
    [InlineData(ScreenEdge.Bottom, ScreenEdge.Top)]
    public void OppositeEdge_ReturnsExpectedOpposite(ScreenEdge input, ScreenEdge expected)
    {
        Assert.Equal(expected, DisplayTopologyMapper.OppositeEdge(input));
    }

    [Fact]
    public void OppositeEdge_InvalidValue_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DisplayTopologyMapper.OppositeEdge((ScreenEdge)99));
    }

    [Theory]
    [InlineData(ScreenEdge.Right, 1919, 0, 0.0)]
    [InlineData(ScreenEdge.Right, 1919, 1079, 1.0)]
    [InlineData(ScreenEdge.Left, 0, 0, 0.0)]
    [InlineData(ScreenEdge.Left, 0, 1079, 1.0)]
    [InlineData(ScreenEdge.Top, 0, 0, 0.0)]
    [InlineData(ScreenEdge.Top, 1919, 0, 1.0)]
    [InlineData(ScreenEdge.Bottom, 0, 1079, 0.0)]
    [InlineData(ScreenEdge.Bottom, 1919, 1079, 1.0)]
    public void TryDetectEdgeExit_SingleMonitor_DetectsAllFourEdgesWithNormalizedPosition(
        ScreenEdge edge,
        int x,
        int y,
        double expectedNormalized)
    {
        var hit = DisplayTopologyMapper.TryDetectEdgeExit(SingleFullHd, edge, new PointInt(x, y), out var normalized);

        Assert.True(hit);
        Assert.Equal(expectedNormalized, normalized, precision: 6);
    }

    [Theory]
    [InlineData(ScreenEdge.Right, 1918, 540)]
    [InlineData(ScreenEdge.Left, 1, 540)]
    [InlineData(ScreenEdge.Top, 960, 1)]
    [InlineData(ScreenEdge.Bottom, 960, 1078)]
    public void TryDetectEdgeExit_SingleMonitor_OnePixelInsideEdge_ReturnsFalse(ScreenEdge edge, int x, int y)
    {
        var hit = DisplayTopologyMapper.TryDetectEdgeExit(SingleFullHd, edge, new PointInt(x, y), out _);

        Assert.False(hit);
    }

    [Fact]
    public void TryDetectEdgeExit_DualUnevenMonitors_IgnoresInteriorBorderAndDeadSpace()
    {
        // 境界 X=0 は左右モニターの内部境界なので Right / Left 離脱にならない
        Assert.False(DisplayTopologyMapper.TryDetectEdgeExit(DualUnevenNegativeLeft, ScreenEdge.Right, new PointInt(0, 500), out _));
        Assert.False(DisplayTopologyMapper.TryDetectEdgeExit(DualUnevenNegativeLeft, ScreenEdge.Left, new PointInt(0, 500), out _));

        // 右モニターの Y 範囲は [200, 1639]。Y=50 は右端モニター上の座標ではないため離脱扱いしない
        Assert.False(DisplayTopologyMapper.TryDetectEdgeExit(DualUnevenNegativeLeft, ScreenEdge.Right, new PointInt(2559, 50), out _));

        // 右モニター最外周 (X=2559) の上端・下端は [0.0, 1.0] に正規化される
        Assert.True(DisplayTopologyMapper.TryDetectEdgeExit(DualUnevenNegativeLeft, ScreenEdge.Right, new PointInt(2559, 200), out var topT));
        Assert.Equal(0.0, topT, precision: 6);

        Assert.True(DisplayTopologyMapper.TryDetectEdgeExit(DualUnevenNegativeLeft, ScreenEdge.Right, new PointInt(2559, 1639), out var bottomT));
        Assert.Equal(1.0, bottomT, precision: 6);

        // 左モニター最外周 (X=-1920) の中央 (Y=540)
        Assert.True(DisplayTopologyMapper.TryDetectEdgeExit(DualUnevenNegativeLeft, ScreenEdge.Left, new PointInt(-1920, 540), out var leftMidT));
        Assert.InRange(leftMidT, 0.49, 0.51);
    }

    [Fact]
    public void TryDetectEdgeExit_TripleStackedRightMonitors_NormalizesAcrossCombinedOuterSpan()
    {
        IReadOnlyList<MonitorRect> monitors =
        [
            new MonitorRect(Left: -1920, Top: 0, Right: 0, Bottom: 1080, IsPrimary: true),
            new MonitorRect(Left: 0, Top: 0, Right: 1920, Bottom: 1080, IsPrimary: false),
            new MonitorRect(Left: 0, Top: 1080, Right: 1920, Bottom: 2160, IsPrimary: false),
        ];

        Assert.True(DisplayTopologyMapper.TryDetectEdgeExit(monitors, ScreenEdge.Right, new PointInt(1919, 0), out var tTop));
        Assert.True(DisplayTopologyMapper.TryDetectEdgeExit(monitors, ScreenEdge.Right, new PointInt(1919, 1080), out var tMid));
        Assert.True(DisplayTopologyMapper.TryDetectEdgeExit(monitors, ScreenEdge.Right, new PointInt(1919, 2159), out var tBottom));

        Assert.Equal(0.0, tTop, precision: 6);
        Assert.InRange(tMid, 0.49, 0.51);
        Assert.Equal(1.0, tBottom, precision: 6);
    }

    [Theory]
    [InlineData(ScreenEdge.Left, 0.5, 2, 540)]
    [InlineData(ScreenEdge.Right, 0.5, 1917, 540)]
    [InlineData(ScreenEdge.Top, 0.5, 960, 2)]
    [InlineData(ScreenEdge.Bottom, 0.5, 960, 1077)]
    public void MapEntryPosition_SingleMonitor_AppliesInsetAndDoesNotImmediatelyRetriggerExit(
        ScreenEdge entryEdge,
        double normalizedPosition,
        int expectedX,
        int expectedY)
    {
        var entry = DisplayTopologyMapper.MapEntryPosition(SingleFullHd, entryEdge, normalizedPosition, insetPixels: 2);

        Assert.Equal(new PointInt(expectedX, expectedY), entry);
        Assert.False(DisplayTopologyMapper.TryDetectEdgeExit(SingleFullHd, entryEdge, entry, out _));
    }

    [Fact]
    public void MapEntryPosition_DeadSpaceGapBetweenEdgeMonitors_ClampsIntoNearestValidMonitor()
    {
        // 左端 (Left=0) に Y=[0,1080) と Y=[1500,2580) の 2 枚があり、間 [1080,1499] がデッドスペース
        IReadOnlyList<MonitorRect> gappedMonitors =
        [
            new MonitorRect(Left: 0, Top: 0, Right: 1920, Bottom: 1080, IsPrimary: true),
            new MonitorRect(Left: 0, Top: 1500, Right: 1920, Bottom: 2580, IsPrimary: false),
        ];

        var entry = DisplayTopologyMapper.MapEntryPosition(gappedMonitors, ScreenEdge.Left, normalizedPosition: 0.5, insetPixels: 2);

        Assert.Equal(2, entry.X);
        Assert.True(
            (entry.Y >= 0 && entry.Y < 1080) || (entry.Y >= 1500 && entry.Y < 2580),
            $"進入座標 Y={entry.Y} がモニター間のデッドスペースに落ちました。");
    }

    [Fact]
    public void MapEntryPosition_OutOfRangeAndNaN_AreClampedSafely()
    {
        var belowZero = DisplayTopologyMapper.MapEntryPosition(SingleFullHd, ScreenEdge.Left, -5.0);
        var aboveOne = DisplayTopologyMapper.MapEntryPosition(SingleFullHd, ScreenEdge.Left, 9.0);
        var nan = DisplayTopologyMapper.MapEntryPosition(SingleFullHd, ScreenEdge.Left, double.NaN);

        Assert.Equal(new PointInt(DisplayTopologyMapper.DefaultInsetPixels, 0), belowZero);
        Assert.Equal(new PointInt(DisplayTopologyMapper.DefaultInsetPixels, 1079), aboveOne);
        Assert.Equal(new PointInt(DisplayTopologyMapper.DefaultInsetPixels, 540), nan);
    }

    [Fact]
    public void ClampToMonitors_ClampsDeadSpaceToNearestMonitor()
    {
        // 左モニター [-1920,0]x[0,1080)、右モニター [0,2560]x[200,1640)
        // 点 (10, 50) は右モニターの上側デッドスペース。
        // 左モニターの最寄り点は (-1, 50)（距離 11）、右モニターの最寄り点は (10, 200)（距離 150）なので (-1, 50) が選ばれる。
        var clampedNearLeft = DisplayTopologyMapper.ClampToMonitors(DualUnevenNegativeLeft, new PointInt(10, 50));
        Assert.Equal(new PointInt(-1, 50), clampedNearLeft);

        // 点 (500, 150) は右モニターの最寄り点 (500, 200)（距離 50）が近い。
        var clampedNearRight = DisplayTopologyMapper.ClampToMonitors(DualUnevenNegativeLeft, new PointInt(500, 150));
        Assert.Equal(new PointInt(500, 200), clampedNearRight);

        // すでにモニター内の座標はそのまま返す。
        var inside = DisplayTopologyMapper.ClampToMonitors(DualUnevenNegativeLeft, new PointInt(-500, 500));
        Assert.Equal(new PointInt(-500, 500), inside);
    }

    [Fact]
    public void GetAnchorPosition_UsesPrimaryMonitorOrFallsBackToFirst()
    {
        var anchorDual = DisplayTopologyMapper.GetAnchorPosition(DualUnevenNegativeLeft);
        Assert.Equal(new PointInt(1280, 920), anchorDual);

        IReadOnlyList<MonitorRect> noPrimary =
        [
            new MonitorRect(Left: -1920, Top: -1080, Right: 0, Bottom: 0, IsPrimary: false),
            new MonitorRect(Left: 0, Top: 0, Right: 1920, Bottom: 1080, IsPrimary: false),
        ];

        var anchorFallback = DisplayTopologyMapper.GetAnchorPosition(noPrimary);
        Assert.Equal(new PointInt(-960, -540), anchorFallback);
    }

    [Theory]
    [InlineData(ScreenEdge.Left, -1, 540, true)]
    [InlineData(ScreenEdge.Left, 0, 540, false)]
    [InlineData(ScreenEdge.Right, 1920, 540, true)]
    [InlineData(ScreenEdge.Right, 1919, 540, false)]
    [InlineData(ScreenEdge.Top, 960, -1, true)]
    [InlineData(ScreenEdge.Top, 960, 0, false)]
    [InlineData(ScreenEdge.Bottom, 960, 1080, true)]
    [InlineData(ScreenEdge.Bottom, 960, 1079, false)]
    public void TryDetectEdgeCross_DetectsStrictBoundaryCrossing(ScreenEdge edge, int x, int y, bool expectedCrossed)
    {
        var crossed = DisplayTopologyMapper.TryDetectEdgeCross(SingleFullHd, edge, new PointInt(x, y), out var normalized);

        Assert.Equal(expectedCrossed, crossed);
        if (crossed)
        {
            Assert.InRange(normalized, 0.49, 0.51);
        }
    }
}
