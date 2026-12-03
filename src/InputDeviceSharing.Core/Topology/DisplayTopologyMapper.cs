using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Core.Topology;

/// <summary>
/// マルチモニター環境における画面端の離脱判定・進入座標マッピング・座標クランプを行う純粋ロジック。
/// </summary>
public static class DisplayTopologyMapper
{
    public const int DefaultInsetPixels = 12;

    public static ScreenEdge OppositeEdge(ScreenEdge edge) => edge switch
    {
        ScreenEdge.Left => ScreenEdge.Right,
        ScreenEdge.Right => ScreenEdge.Left,
        ScreenEdge.Top => ScreenEdge.Bottom,
        ScreenEdge.Bottom => ScreenEdge.Top,
        _ => throw new ArgumentOutOfRangeException(nameof(edge), edge, "未定義の ScreenEdge です。"),
    };

    /// <summary>
    /// ホスト側の現在カーソル位置が、指定された <paramref name="exitEdge"/> の最外周端に到達したかを判定する。
    /// 最外周端を構成するいずれかのモニターに属する（または隣接する）範囲にある場合のみ true を返し、
    /// その外周辺の垂直（または水平）方向スパンに対する正規化位置 [0.0, 1.0] を出力する。
    /// </summary>
    public static bool TryDetectEdgeExit(
        IReadOnlyList<MonitorRect> monitors,
        ScreenEdge exitEdge,
        PointInt cursor,
        out double normalizedPosition)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        ValidateEdge(exitEdge);

        normalizedPosition = 0.0;
        if (monitors.Count == 0)
        {
            return false;
        }

        var (outerBoundary, spanStart, spanEnd) = GetOuterEdgeBounds(monitors, exitEdge);

        var reachedOuterBoundary = exitEdge switch
        {
            ScreenEdge.Left => cursor.X <= outerBoundary,
            ScreenEdge.Right => cursor.X >= outerBoundary - 1,
            ScreenEdge.Top => cursor.Y <= outerBoundary,
            ScreenEdge.Bottom => cursor.Y >= outerBoundary - 1,
            _ => false,
        };

        if (!reachedOuterBoundary)
        {
            return false;
        }

        if (!IsAlignedWithOuterEdgeMonitor(monitors, exitEdge, outerBoundary, cursor))
        {
            return false;
        }

        var perpendicularCoord = IsVerticalEdge(exitEdge) ? cursor.Y : cursor.X;
        normalizedPosition = NormalizeCoordinate(perpendicularCoord, spanStart, spanEnd);
        return true;
    }

    /// <summary>
    /// クライアント側の仮想カーソル候補位置が、指定された <paramref name="exitEdge"/> の最外周端を
    /// 外側へ越えたかを判定し、正規化位置 [0.0, 1.0] を出力する。
    /// </summary>
    public static bool TryDetectEdgeCross(
        IReadOnlyList<MonitorRect> monitors,
        ScreenEdge exitEdge,
        PointInt candidate,
        out double normalizedPosition)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        ValidateEdge(exitEdge);

        normalizedPosition = 0.0;
        if (monitors.Count == 0)
        {
            return false;
        }

        var (outerBoundary, spanStart, spanEnd) = GetOuterEdgeBounds(monitors, exitEdge);

        var crossedOuterBoundary = exitEdge switch
        {
            ScreenEdge.Left => candidate.X < outerBoundary,
            ScreenEdge.Right => candidate.X >= outerBoundary,
            ScreenEdge.Top => candidate.Y < outerBoundary,
            ScreenEdge.Bottom => candidate.Y >= outerBoundary,
            _ => false,
        };

        if (!crossedOuterBoundary)
        {
            return false;
        }

        var perpendicularCoord = IsVerticalEdge(exitEdge) ? candidate.Y : candidate.X;
        normalizedPosition = NormalizeCoordinate(perpendicularCoord, spanStart, spanEnd);
        return true;
    }

    /// <summary>
    /// 正規化位置 [0.0, 1.0] を、<paramref name="entryEdge"/> に面したモニター内の有効なピクセル座標へ変換する。
    /// 進入直後の再離脱を防ぐため <paramref name="insetPixels"/> 分だけ内側へオフセットし、
    /// モニター間の空き領域（デッドスペース）に落ちないよう最も近い端モニター内へクランプする。
    /// </summary>
    public static PointInt MapEntryPosition(
        IReadOnlyList<MonitorRect> monitors,
        ScreenEdge entryEdge,
        double normalizedPosition,
        int insetPixels = DefaultInsetPixels)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        if (monitors.Count == 0)
        {
            throw new ArgumentException("モニター一覧は 1 つ以上必要です。", nameof(monitors));
        }

        ValidateEdge(entryEdge);
        ArgumentOutOfRangeException.ThrowIfNegative(insetPixels);

        var clampedT = double.IsNaN(normalizedPosition)
            ? 0.5
            : Math.Clamp(normalizedPosition, 0.0, 1.0);

        var (outerBoundary, spanStart, spanEnd) = GetOuterEdgeBounds(monitors, entryEdge);
        var span = Math.Max(0, (spanEnd - 1) - spanStart);
        var targetPerpendicular = spanStart + (int)Math.Round(clampedT * span, MidpointRounding.AwayFromZero);

        var bestMonitor = default(MonitorRect);
        var bestDistance = long.MaxValue;
        var found = false;

        for (var i = 0; i < monitors.Count; i++)
        {
            var monitor = monitors[i];
            if (!IsOnOuterEdge(monitor, entryEdge, outerBoundary))
            {
                continue;
            }

            var (mStart, mMax) = GetPerpendicularPixelRange(monitor, entryEdge);
            var clampedCoord = Math.Clamp(targetPerpendicular, mStart, mMax);
            var distance = Math.Abs((long)targetPerpendicular - clampedCoord);

            if (!found || distance < bestDistance)
            {
                bestMonitor = monitor;
                bestDistance = distance;
                found = true;
            }
        }

        var maxX = Math.Max(bestMonitor.Left, bestMonitor.Right - 1);
        var maxY = Math.Max(bestMonitor.Top, bestMonitor.Bottom - 1);

        return entryEdge switch
        {
            ScreenEdge.Left => new PointInt(
                Math.Clamp(bestMonitor.Left + insetPixels, bestMonitor.Left, maxX),
                Math.Clamp(targetPerpendicular, bestMonitor.Top, maxY)),
            ScreenEdge.Right => new PointInt(
                Math.Clamp(maxX - insetPixels, bestMonitor.Left, maxX),
                Math.Clamp(targetPerpendicular, bestMonitor.Top, maxY)),
            ScreenEdge.Top => new PointInt(
                Math.Clamp(targetPerpendicular, bestMonitor.Left, maxX),
                Math.Clamp(bestMonitor.Top + insetPixels, bestMonitor.Top, maxY)),
            ScreenEdge.Bottom => new PointInt(
                Math.Clamp(targetPerpendicular, bestMonitor.Left, maxX),
                Math.Clamp(maxY - insetPixels, bestMonitor.Top, maxY)),
            _ => throw new ArgumentOutOfRangeException(nameof(entryEdge), entryEdge, "未定義の ScreenEdge です。"),
        };
    }

    /// <summary>
    /// 指定された座標がいずれかのモニター内にある場合はそのまま返し、
    /// モニター外（デッドスペース等）にある場合は最も近いモニター内の有効ピクセルへクランプする。
    /// </summary>
    public static PointInt ClampToMonitors(IReadOnlyList<MonitorRect> monitors, PointInt point)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        if (monitors.Count == 0)
        {
            throw new ArgumentException("モニター一覧は 1 つ以上必要です。", nameof(monitors));
        }

        var bestPoint = point;
        var bestDistanceSq = long.MaxValue;

        for (var i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            var maxX = Math.Max(m.Left, m.Right - 1);
            var maxY = Math.Max(m.Top, m.Bottom - 1);

            if (point.X >= m.Left && point.X <= maxX && point.Y >= m.Top && point.Y <= maxY)
            {
                return point;
            }

            var clampedX = Math.Clamp(point.X, m.Left, maxX);
            var clampedY = Math.Clamp(point.Y, m.Top, maxY);
            var dx = (long)point.X - clampedX;
            var dy = (long)point.Y - clampedY;
            var distanceSq = (dx * dx) + (dy * dy);

            if (distanceSq < bestDistanceSq)
            {
                bestDistanceSq = distanceSq;
                bestPoint = new PointInt(clampedX, clampedY);
            }
        }

        return bestPoint;
    }

    /// <summary>
    /// プライマリモニター（存在しない場合は先頭モニター）の中央座標をアンカー位置として返す。
    /// </summary>
    public static PointInt GetAnchorPosition(IReadOnlyList<MonitorRect> monitors)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        if (monitors.Count == 0)
        {
            throw new ArgumentException("モニター一覧は 1 つ以上必要です。", nameof(monitors));
        }

        var target = monitors[0];
        for (var i = 0; i < monitors.Count; i++)
        {
            if (monitors[i].IsPrimary)
            {
                target = monitors[i];
                break;
            }
        }

        var maxX = Math.Max(target.Left, target.Right - 1);
        var maxY = Math.Max(target.Top, target.Bottom - 1);
        var centerX = Math.Clamp(target.Left + (target.Width / 2), target.Left, maxX);
        var centerY = Math.Clamp(target.Top + (target.Height / 2), target.Top, maxY);
        return new PointInt(centerX, centerY);
    }

    private static (int OuterBoundary, int SpanStart, int SpanEnd) GetOuterEdgeBounds(
        IReadOnlyList<MonitorRect> monitors,
        ScreenEdge edge)
    {
        var outerBoundary = edge switch
        {
            ScreenEdge.Left => int.MaxValue,
            ScreenEdge.Right => int.MinValue,
            ScreenEdge.Top => int.MaxValue,
            ScreenEdge.Bottom => int.MinValue,
            _ => throw new ArgumentOutOfRangeException(nameof(edge), edge, "未定義の ScreenEdge です。"),
        };

        for (var i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            outerBoundary = edge switch
            {
                ScreenEdge.Left => Math.Min(outerBoundary, m.Left),
                ScreenEdge.Right => Math.Max(outerBoundary, m.Right),
                ScreenEdge.Top => Math.Min(outerBoundary, m.Top),
                ScreenEdge.Bottom => Math.Max(outerBoundary, m.Bottom),
                _ => outerBoundary,
            };
        }

        var spanStart = int.MaxValue;
        var spanEnd = int.MinValue;
        var isVertical = IsVerticalEdge(edge);

        for (var i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            if (!IsOnOuterEdge(m, edge, outerBoundary))
            {
                continue;
            }

            if (isVertical)
            {
                spanStart = Math.Min(spanStart, m.Top);
                spanEnd = Math.Max(spanEnd, m.Bottom);
            }
            else
            {
                spanStart = Math.Min(spanStart, m.Left);
                spanEnd = Math.Max(spanEnd, m.Right);
            }
        }

        return (outerBoundary, spanStart, spanEnd);
    }

    private static bool IsAlignedWithOuterEdgeMonitor(
        IReadOnlyList<MonitorRect> monitors,
        ScreenEdge edge,
        int outerBoundary,
        PointInt cursor)
    {
        var perpendicularCoord = IsVerticalEdge(edge) ? cursor.Y : cursor.X;

        for (var i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            if (!IsOnOuterEdge(m, edge, outerBoundary))
            {
                continue;
            }

            var (mStart, mMax) = GetPerpendicularPixelRange(m, edge);
            if (perpendicularCoord >= mStart && perpendicularCoord <= mMax)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsOnOuterEdge(MonitorRect monitor, ScreenEdge edge, int outerBoundary) => edge switch
    {
        ScreenEdge.Left => monitor.Left == outerBoundary,
        ScreenEdge.Right => monitor.Right == outerBoundary,
        ScreenEdge.Top => monitor.Top == outerBoundary,
        ScreenEdge.Bottom => monitor.Bottom == outerBoundary,
        _ => false,
    };

    private static (int Start, int MaxPixel) GetPerpendicularPixelRange(MonitorRect monitor, ScreenEdge edge) =>
        IsVerticalEdge(edge)
            ? (monitor.Top, Math.Max(monitor.Top, monitor.Bottom - 1))
            : (monitor.Left, Math.Max(monitor.Left, monitor.Right - 1));

    private static double NormalizeCoordinate(int coordinate, int spanStart, int spanEnd)
    {
        var span = (spanEnd - 1) - spanStart;
        if (span <= 0)
        {
            return 0.0;
        }

        return Math.Clamp((double)(coordinate - spanStart) / span, 0.0, 1.0);
    }

    private static bool IsVerticalEdge(ScreenEdge edge) =>
        edge is ScreenEdge.Left or ScreenEdge.Right;

    private static void ValidateEdge(ScreenEdge edge)
    {
        if (edge is not (ScreenEdge.Left or ScreenEdge.Right or ScreenEdge.Top or ScreenEdge.Bottom))
        {
            throw new ArgumentOutOfRangeException(nameof(edge), edge, "未定義の ScreenEdge です。");
        }
    }
}
