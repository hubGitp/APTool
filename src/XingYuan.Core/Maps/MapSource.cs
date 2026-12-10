using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XingYuan.Core.Maps;

/// <summary>
/// 源数据目录的读入。约定一个图一个目录：
/// <code>
/// data/map/raw/&lt;mapId&gt;/map.json       必需：{"map","name","source"}
///                        points.json    可选：{"points":[{id,kind,x,z,label?}]}
///                        teleports.json 可选：{"teleports":[{id,pointId,x,z,name?}]}
///                        regions.json   可选：{"regions":[{id,kind,polygon:[[x,z],...]}]}
///                        navmesh.json   可选：{"navmesh":[{id,kind,polygon:[[x,z],...]}]}
/// </code>
/// 拆成多份文件是刻意的：点位改了只在 <c>points.json</c> 里出 diff，导航面片改了不牵连点位。
/// 缺文件不算错（可以只有点位没有导航面），但一个图里一个数据都没有就是错。
/// </summary>
public static class MapSource
{
    public const string MetaFile = "map.json";
    public const string PointsFile = "points.json";
    public const string TeleportsFile = "teleports.json";
    public const string RegionsFile = "regions.json";
    public const string NavMeshFile = "navmesh.json";

    /// <summary>源坐标的合法上限（米）。超过它一定是采集/换算出了错，不是"地图很大"。</summary>
    public const double MaxCoordinate = 200_000;

    /// <summary>按 <paramref name="mapDir"/> 读一份源数据。<paramref name="origin"/> 取目录名，用于错误码里的定位。</summary>
    public static MapPackage ReadDirectory(string mapDir, string? mapId = null)
    {
        if (!Directory.Exists(mapDir))
        {
            throw new MapSourceException("source-missing", mapId ?? mapDir, "目录不存在");
        }

        var origin = mapId ?? new DirectoryInfo(mapDir).Name;
        var metaPath = Path.Combine(mapDir, MetaFile);
        if (!File.Exists(metaPath))
        {
            throw new MapSourceException("source-missing", origin, $"缺 {MetaFile}");
        }

        var sources = new List<MapSourceFile>();
        var meta = ReadObject(metaPath, origin, sources);
        var declaredMap = RequiredString(meta, "map", origin);
        var name = RequiredString(meta, "name", origin);
        var source = RequiredString(meta, "source", origin);

        if (mapId is not null && !string.Equals(declaredMap, mapId, StringComparison.Ordinal))
        {
            throw new MapSourceException("map-id-mismatch", origin,
                $"目录名 {mapId} 与 {MetaFile} 里的 map={declaredMap} 不一致");
        }

        var points = ReadPoints(Path.Combine(mapDir, PointsFile), origin, sources);
        var teleports = ReadTeleports(Path.Combine(mapDir, TeleportsFile), origin, sources);
        var regions = ReadPolygons(Path.Combine(mapDir, RegionsFile), "regions", origin, sources)
            .Select(p => new MapRegion(p.Id, p.Tag, p.Polygon)).ToList();
        var nav = ReadPolygons(Path.Combine(mapDir, NavMeshFile), "navmesh", origin, sources)
            .Select(p => new MapNavPolygon(p.Id, p.Tag, p.Polygon)).ToList();

        return new MapPackage(declaredMap, name, source, points, teleports, regions, nav, sources).Normalize();
    }

    private static List<MapPoint> ReadPoints(string path, string origin, List<MapSourceFile> sources)
    {
        var result = new List<MapPoint>();
        if (!File.Exists(path)) return result;

        var node = ReadObject(path, origin, sources);
        foreach (var item in Array(node, "points", origin, path))
        {
            var point = item as JsonObject ?? throw new MapSourceException("bad-json", origin, "points 里有非对象");
            var id = RequiredString(point, "id", origin);
            if (!MapPackage.TryParsePointKind(RequiredString(point, "kind", origin), out var kind))
            {
                throw new MapSourceException("unknown-kind", origin, $"点位 {id} 的 kind 不认识");
            }

            result.Add(new MapPoint(id, kind, RequiredNumber(point, "x", origin), RequiredNumber(point, "z", origin),
                OptionalString(point, "label"),
                OptionalNumber(point, "y")));
        }

        return result;
    }

    private static List<MapTeleport> ReadTeleports(string path, string origin, List<MapSourceFile> sources)
    {
        var result = new List<MapTeleport>();
        if (!File.Exists(path)) return result;

        var node = ReadObject(path, origin, sources);
        foreach (var item in Array(node, "teleports", origin, path))
        {
            var teleport = item as JsonObject ?? throw new MapSourceException("bad-json", origin, "teleports 里有非对象");
            result.Add(new MapTeleport(
                RequiredString(teleport, "id", origin),
                RequiredString(teleport, "pointId", origin),
                RequiredNumber(teleport, "x", origin),
                RequiredNumber(teleport, "z", origin),
                OptionalString(teleport, "name"),
                OptionalNumber(teleport, "y")));
        }

        return result;
    }

    private static List<(string Id, MapRegionTag Tag, IReadOnlyList<Vec2> Polygon)> ReadPolygons(
        string path, string property, string origin, List<MapSourceFile> sources)
    {
        var result = new List<(string, MapRegionTag, IReadOnlyList<Vec2>)>();
        if (!File.Exists(path)) return result;

        var node = ReadObject(path, origin, sources);
        foreach (var item in Array(node, property, origin, path))
        {
            var polygon = item as JsonObject ?? throw new MapSourceException("bad-json", origin, $"{property} 里有非对象");
            var id = RequiredString(polygon, "id", origin);
            if (!MapPackage.TryParseRegionTag(OptionalString(polygon, "kind"), out var tag))
            {
                throw new MapSourceException("unknown-kind", origin, $"{property} 里 {id} 的 kind 不认识");
            }

            var ring = new List<Vec2>();
            foreach (var pair in Array(polygon, "polygon", origin, path))
            {
                if (pair is not JsonArray arr || arr.Count != 2)
                {
                    throw new MapSourceException("bad-json", origin, $"{property} 里 {id} 的顶点不是 [x,z]");
                }

                ring.Add(new Vec2(AsNumber(arr[0], origin, $"{id}.x"), AsNumber(arr[1], origin, $"{id}.z")));
            }

            result.Add((id, tag, ring));
        }

        return result;
    }

    private static JsonObject ReadObject(string path, string origin, List<MapSourceFile> sources)
    {
        var bytes = File.ReadAllBytes(path);
        sources.Add(new MapSourceFile(
            RelativeName(path),
            Convert.ToHexStringLower(SHA256.HashData(bytes)),
            bytes.Length));

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(Encoding.UTF8.GetString(bytes));
        }
        catch (JsonException ex)
        {
            throw new MapSourceException("bad-json", origin, $"{RelativeName(path)}: {ex.Message}");
        }

        return root as JsonObject
               ?? throw new MapSourceException("bad-json", origin, $"{RelativeName(path)} 的根不是对象");
    }

    /// <summary>源文件在错误信息里的短名：只要文件名，不带机器上的绝对路径。</summary>
    private static string RelativeName(string path) => Path.GetFileName(path);

    private static JsonArray Array(JsonObject obj, string property, string origin, string path)
    {
        if (obj[property] is JsonArray array) return array;
        if (obj[property] is null && property is "points" or "teleports" or "regions" or "navmesh")
        {
            // 空文件（或只有 schema）等价于"这份没数据"，不当成错。
            return [];
        }

        throw new MapSourceException("bad-json", origin, $"{RelativeName(path)} 缺数组 {property}");
    }

    private static string RequiredString(JsonObject obj, string property, string origin) =>
        OptionalString(obj, property) is { Length: > 0 } text
            ? text
            : throw new MapSourceException("bad-json", origin, $"缺字符串 {property}");

    private static string? OptionalString(JsonObject obj, string property) =>
        obj[property] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static double? OptionalNumber(JsonObject obj, string property) =>
        obj[property] is JsonValue value && value.TryGetValue<double>(out var number) ? number : null;

    private static double RequiredNumber(JsonObject obj, string property, string origin) =>
        AsNumber(obj[property], origin, property);

    private static double AsNumber(JsonNode? node, string origin, string what)
    {
        if (node is JsonValue value && value.TryGetValue<double>(out var number)) return number;
        throw new MapSourceException("bad-json", origin, $"{what} 不是数字");
    }
}
