namespace XingYuan.Core.Navigation;

public enum RoutePointKind
{
    /// <summary>普通路点：走到即完成。</summary>
    Waypoint = 0,
    /// <summary>采集/交互点：到位后按 F 并确认结果。</summary>
    Action = 1,
    /// <summary>传送锚点：先从地图传送，再执行后续段。</summary>
    Starvein = 2,
    /// <summary>落脚点：传送/飞行结束后的稳定位置。</summary>
    Landing = 3,
}

public readonly record struct RoutePoint(
    string Id,
    double X,
    double Z,
    RoutePointKind Kind = RoutePointKind.Waypoint,
    int MarkerId = 0,
    double ArriveRadius = 2.5)
{
    public Vec2 Planar => new(X, Z);
}

public sealed record RouteSegment(
    string Id,
    string Name,
    IReadOnlyList<RoutePoint> Points,
    bool Flying = false,
    bool Mounted = false,
    string? StartAnchor = null)
{
    public double Length()
    {
        var sum = 0.0;
        for (var i = 1; i < Points.Count; i++)
        {
            sum += Vec2.Distance(Points[i - 1].Planar, Points[i].Planar);
        }

        return sum;
    }
}

public sealed record RouteDefinition(
    string Id,
    string Name,
    string MapId,
    IReadOnlyList<RouteSegment> Segments,
    string? CombatPlanId = null,
    int LoopCount = 1)
{
    public RouteSegment? Segment(string segmentId)
        => Segments.FirstOrDefault(s => string.Equals(s.Id, segmentId, StringComparison.Ordinal));
}

/// <summary>
/// 路线执行用的几何工具：最近点投影、剩余距离、分段进度。
/// 纯函数，回放测试不需要游戏窗口。
/// </summary>
public static class RouteGeometry
{
    /// <summary>把当前位置投影到折线上，返回最近段索引与投影点，用于“回到路线”。</summary>
    public static (int SegmentIndex, Vec2 Projected, double Distance) ProjectOnto(
        IReadOnlyList<Vec2> polyline,
        Vec2 position)
    {
        if (polyline.Count == 0) return (-1, position, double.MaxValue);
        if (polyline.Count == 1) return (0, polyline[0], Vec2.Distance(polyline[0], position));

        var bestIndex = 0;
        var bestPoint = polyline[0];
        var bestDistance = double.MaxValue;

        for (var i = 1; i < polyline.Count; i++)
        {
            var a = polyline[i - 1];
            var b = polyline[i];
            var ab = b - a;
            var lengthSquared = ab.LengthSquared;
            double t = 0;
            if (lengthSquared > 1e-9)
            {
                t = Math.Clamp(Vec2.Dot(position - a, ab) / lengthSquared, 0, 1);
            }

            var p = a + ab * t;
            var distance = Vec2.Distance(p, position);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                bestPoint = p;
                bestIndex = i - 1;
            }
        }

        return (bestIndex, bestPoint, bestDistance);
    }

    public static double RemainingDistance(IReadOnlyList<Vec2> polyline, Vec2 position)
    {
        if (polyline.Count == 0) return double.MaxValue;
        if (polyline.Count == 1) return Vec2.Distance(polyline[0], position);

        var (index, projected, _) = ProjectOnto(polyline, position);
        if (index < 0) return double.MaxValue;

        var remaining = Vec2.Distance(projected, polyline[index + 1]);
        for (var i = index + 1; i < polyline.Count - 1; i++)
        {
            remaining += Vec2.Distance(polyline[i], polyline[i + 1]);
        }

        return remaining;
    }
}
