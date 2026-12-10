namespace XingYuan.Core.Maps;

/// <summary>校验发现的单条问题。<see cref="Code"/> 是稳定说法，断言和导入失败信息共用它。</summary>
public sealed record MapIssue(string Code, string Target, string Message, bool Fatal = true)
{
    public override string ToString() => $"{(Fatal ? "error" : "warn")}:{Code}:{Target}: {Message}";
}

/// <summary>
/// 导入前的硬性校验。原则：能在导入时挡住的错，绝不留给运行时——
/// 运行时表现是「人物卡在墙角」，那种现象没人能追回到一条坏坐标。
/// </summary>
public static class MapValidator
{
    public static IReadOnlyList<MapIssue> Validate(MapPackage package)
    {
        var issues = new List<MapIssue>();

        if (package.Points.Count == 0 && package.Regions.Count == 0 && package.NavMesh.Count == 0)
        {
            issues.Add(new MapIssue("source-empty", package.MapId, "点位、区域、导航面片都是空的；这张图没有可用数据"));
        }

        CheckUniqueIds(package.Points.Select(p => p.Id), "point", issues);
        CheckUniqueIds(package.Teleports.Select(t => t.Id), "teleport", issues);
        CheckUniqueIds(package.Regions.Select(r => r.Id), "region", issues);
        CheckUniqueIds(package.NavMesh.Select(n => n.Id), "navmesh", issues);

        foreach (var point in package.Points)
        {
            CheckCoordinate(point.X, point.Z, $"point:{point.Id}", issues);
        }

        foreach (var teleport in package.Teleports)
        {
            CheckCoordinate(teleport.X, teleport.Z, $"teleport:{teleport.Id}", issues);
            var anchor = package.FindPoint(teleport.PointId);
            if (anchor is null)
            {
                issues.Add(new MapIssue("teleport-point-missing", $"teleport:{teleport.Id}",
                    $"pointId={teleport.PointId} 不在 points 里"));
                continue;
            }

            var drift = Vec2.Distance(anchor.Planar, teleport.Planar);
            if (drift > 30)
            {
                issues.Add(new MapIssue("teleport-anchor-drift", $"teleport:{teleport.Id}",
                    $"与锚点 {anchor.Id} 相距 {drift:0.#}m，疑似采错点", Fatal: false));
            }
        }

        foreach (var region in package.Regions)
        {
            CheckPolygon(region.Id, MapPackage.ToName(region.Tag), region.Polygon, "region", issues);
        }

        foreach (var polygon in package.NavMesh)
        {
            CheckPolygon(polygon.Id, MapPackage.ToName(polygon.Tag), polygon.Polygon, "navmesh", issues);
        }

        return issues;
    }

    private static void CheckUniqueIds(IEnumerable<string> ids, string collection, List<MapIssue> issues)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                issues.Add(new MapIssue("bad-id", collection, "id 是空的"));
                continue;
            }

            if (!seen.Add(id))
            {
                issues.Add(new MapIssue("duplicate-id", $"{collection}:{id}", $"{collection} 里 id 重复"));
            }
        }
    }

    private static void CheckCoordinate(double x, double z, string target, List<MapIssue> issues)
    {
        if (!double.IsFinite(x) || !double.IsFinite(z))
        {
            issues.Add(new MapIssue("bad-coordinate", target, $"坐标不是有限数 ({x},{z})"));
            return;
        }

        if (Math.Abs(x) > MapSource.MaxCoordinate || Math.Abs(z) > MapSource.MaxCoordinate)
        {
            issues.Add(new MapIssue("bad-coordinate", target,
                $"坐标超出 ±{MapSource.MaxCoordinate:0}m 上限 ({x:0.###},{z:0.###})"));
        }
    }

    private static void CheckPolygon(
        string id, string kind, IReadOnlyList<Vec2> polygon, string collection, List<MapIssue> issues)
    {
        var target = $"{collection}:{id}";
        if (polygon.Count < 3)
        {
            issues.Add(new MapIssue("polygon-too-few-points", target, $"只有 {polygon.Count} 个顶点，至少要 3 个"));
            return;
        }

        foreach (var vertex in polygon)
        {
            CheckCoordinate(vertex.X, vertex.Y, target, issues);
        }

        if (Math.Abs(MapGeometry.SignedArea(polygon)) < 0.5)
        {
            issues.Add(new MapIssue("polygon-degenerate", target,
                $"{kind} 多边形面积不足 0.5m²，光栅化后会整块消失"));
        }
    }
}
