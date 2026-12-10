namespace XingYuan.Core.Maps;

/// <summary>
/// 地图几何的常用判定。光栅化、最近点位、区域查询都从这里取，避免三处各自写一份射线法。
/// </summary>
public static class MapGeometry
{
    /// <summary>有符号面积（逆时针为正）。绝对值就是面积。</summary>
    public static double SignedArea(IReadOnlyList<Vec2> polygon)
    {
        if (polygon.Count < 3) return 0;

        var sum = 0.0;
        for (var i = 0; i < polygon.Count; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % polygon.Count];
            sum += (a.X * b.Y) - (b.X * a.Y);
        }

        return sum / 2;
    }

    public static double Area(IReadOnlyList<Vec2> polygon) => Math.Abs(SignedArea(polygon));

    public static Bounds BoundsOf(IReadOnlyList<Vec2> polygon)
    {
        if (polygon.Count == 0) return default;

        double minX = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        foreach (var v in polygon)
        {
            if (v.X < minX) minX = v.X;
            if (v.X > maxX) maxX = v.X;
            if (v.Y < minZ) minZ = v.Y;
            if (v.Y > maxZ) maxZ = v.Y;
        }

        return new Bounds(minX, minZ, maxX, maxZ);
    }

    /// <summary>射线法；落在边上算在里面（光栅化时贴边不该出现半年份的空洞）。</summary>
    public static bool Contains(IReadOnlyList<Vec2> polygon, Vec2 point)
    {
        if (polygon.Count < 3) return false;

        var inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            var a = polygon[i];
            var b = polygon[j];
            if (OnSegment(a, b, point)) return true;

            var crosses = (a.Y > point.Y) != (b.Y > point.Y);
            if (crosses)
            {
                var t = (point.Y - a.Y) / (b.Y - a.Y);
                if (point.X < a.X + (t * (b.X - a.X))) inside = !inside;
            }
        }

        return inside;
    }

    private static bool OnSegment(Vec2 a, Vec2 b, Vec2 p)
    {
        var cross = Vec2.Cross(b - a, p - a);
        if (Math.Abs(cross) > 1e-9) return false;

        return p.X >= Math.Min(a.X, b.X) - 1e-9 && p.X <= Math.Max(a.X, b.X) + 1e-9 &&
               p.Y >= Math.Min(a.Y, b.Y) - 1e-9 && p.Y <= Math.Max(a.Y, b.Y) + 1e-9;
    }

    /// <summary>点到线段的距离（卡住检测、路线投影之外的地方用）。</summary>
    public static double DistanceToSegment(Vec2 p, Vec2 a, Vec2 b)
    {
        var ab = b - a;
        var lengthSquared = ab.LengthSquared;
        if (lengthSquared < 1e-12) return Vec2.Distance(p, a);

        var t = Math.Clamp(Vec2.Dot(p - a, ab) / lengthSquared, 0, 1);
        return Vec2.Distance(p, a + (ab * t));
    }

    /// <summary>离给定点最近的点位（同距离时按 id 排序取第一个，保证结果稳定）。</summary>
    public static MapPoint? NearestPoint(IEnumerable<MapPoint> points, Vec2 position)
    {
        MapPoint? best = null;
        var bestDistance = double.PositiveInfinity;
        foreach (var point in points.OrderBy(p => p.Id, StringComparer.Ordinal))
        {
            var distance = Vec2.Distance(point.Planar, position);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = point;
            }
        }

        return best;
    }

    /// <summary>
    /// 位置落在哪些区域里。返回时按「障碍 &gt; 水 &gt; 路 &gt; 可走 &gt; 其它」收窄：
    /// 一块水塘盖在路面上，路就不该还算能走。
    /// </summary>
    public static MapRegionTag? TagAt(MapPackage package, Vec2 position)
    {
        MapRegionTag? result = null;
        foreach (var region in package.Regions)
        {
            if (!Contains(region.Polygon, position)) continue;
            if (result is null || Priority(region.Tag) > Priority(result.Value)) result = region.Tag;
        }

        return result;
    }

    private static int Priority(MapRegionTag tag) => tag switch
    {
        MapRegionTag.Obstacle => 5,
        MapRegionTag.Water => 4,
        MapRegionTag.Road => 3,
        MapRegionTag.Walkable => 2,
        MapRegionTag.Combat => 1,
        MapRegionTag.Safe => 1,
        _ => 0,
    };
}
