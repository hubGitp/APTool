using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XingYuan.Core.Maps;

/// <summary>点位类别。字符串形式就是数据文件里的 <c>kind</c>，改名等于改数据格式。</summary>
public enum MapPointKind
{
    Waypoint,
    Resource,
    Chest,
    Boss,
    Poi,
}

/// <summary>区域/导航多边形的语义标签。光栅化时按它决定「能不能走、是不是水、是不是路」。</summary>
public enum MapRegionTag
{
    Walkable,
    Road,
    Water,
    Obstacle,
    Combat,
    Safe,
}

/// <summary>
/// 一个地图点位。<see cref="X"/>/<see cref="Z"/> 是世界平面坐标（米），与 <see cref="Vec2.X"/>/<see cref="Vec2.Y"/> 对齐。
/// <see cref="Y"/> 是高度（米，游戏里叫 wy）；拿不到高度时为 null，界面必须显示「高度未知」而不是 0。
/// </summary>
public sealed record MapPoint(string Id, MapPointKind Kind, double X, double Z, string? Label = null, double? Y = null)
{
    public Vec2 Planar => new(X, Z);
}

/// <summary>传送锚点：既记坐标，也记它对应哪个点位（<see cref="PointId"/> 必须存在，校验里硬性要求）。</summary>
public sealed record MapTeleport(string Id, string PointId, double X, double Z, string? Name = null, double? Y = null)
{
    public Vec2 Planar => new(X, Z);
}

/// <summary>区域多边形（凸凹都行，但必须不退化）。<see cref="Polygon"/> 首尾不重复。</summary>
public sealed record MapRegion(string Id, MapRegionTag Tag, IReadOnlyList<Vec2> Polygon);

/// <summary>导航多边形（来自 navmesh 导出或自采描边），光栅化到 1m 网格用。</summary>
public sealed record MapNavPolygon(string Id, MapRegionTag Tag, IReadOnlyList<Vec2> Polygon);

/// <summary>导入时消费过的源文件；<see cref="Sha256"/> 进清单，用来审「产物到底出自哪版源数据」。</summary>
public sealed record MapSourceFile(string Path, string Sha256, long Bytes);

/// <summary>
/// 导入产物：一张图的全部可查询数据。所有集合按 id 排序（<see cref="Normalize"/> 负责），
/// 这样同样的源数据永远写出同样的字节——diff 里出现的每一行都能追到源文件改动。
/// </summary>
public sealed record MapPackage(
    string MapId,
    string Name,
    string Source,
    IReadOnlyList<MapPoint> Points,
    IReadOnlyList<MapTeleport> Teleports,
    IReadOnlyList<MapRegion> Regions,
    IReadOnlyList<MapNavPolygon> NavMesh,
    IReadOnlyList<MapSourceFile> Sources)
{
    /// <summary>产物 schema 版本。加字段必须同时加校验与说明，不能悄悄改格式。</summary>
    public const int SchemaVersion = 1;

    /// <summary>坐标保留位数。三位的分辨率是 1mm，远超游戏内可见误差，同时挡住 double 噪声。</summary>
    public const int CoordinateDigits = 3;

    public static IReadOnlySet<string> PointKindNames { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "waypoint", "resource", "chest", "boss", "poi",
    };

    public static IReadOnlySet<string> RegionTagNames { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "walkable", "road", "water", "obstacle", "combat", "safe",
    };

    public static string ToName(MapPointKind kind) => kind switch
    {
        MapPointKind.Waypoint => "waypoint",
        MapPointKind.Resource => "resource",
        MapPointKind.Chest => "chest",
        MapPointKind.Boss => "boss",
        MapPointKind.Poi => "poi",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static string ToName(MapRegionTag tag) => tag switch
    {
        MapRegionTag.Walkable => "walkable",
        MapRegionTag.Road => "road",
        MapRegionTag.Water => "water",
        MapRegionTag.Obstacle => "obstacle",
        MapRegionTag.Combat => "combat",
        MapRegionTag.Safe => "safe",
        _ => throw new ArgumentOutOfRangeException(nameof(tag)),
    };

    public static bool TryParsePointKind(string? text, out MapPointKind kind)
    {
        switch (text)
        {
            case "waypoint": kind = MapPointKind.Waypoint; return true;
            case "resource": kind = MapPointKind.Resource; return true;
            case "chest": kind = MapPointKind.Chest; return true;
            case "boss": kind = MapPointKind.Boss; return true;
            case "poi": kind = MapPointKind.Poi; return true;
            default: kind = default; return false;
        }
    }

    public static bool TryParseRegionTag(string? text, out MapRegionTag tag)
    {
        switch (text)
        {
            case "walkable": tag = MapRegionTag.Walkable; return true;
            case "road": tag = MapRegionTag.Road; return true;
            case "water": tag = MapRegionTag.Water; return true;
            case "obstacle": tag = MapRegionTag.Obstacle; return true;
            case "combat": tag = MapRegionTag.Combat; return true;
            case "safe": tag = MapRegionTag.Safe; return true;
            default: tag = default; return false;
        }
    }

    /// <summary>按 id 排序 + 坐标定精度。导入的最后一步一定要过它，否则「逐字节一致」不成立。</summary>
    public MapPackage Normalize() => this with
    {
        Points = Points
            .Select(p => p with { X = Round(p.X), Z = Round(p.Z), Y = RoundHeight(p.Y) })
            .OrderBy(p => p.Id, StringComparer.Ordinal)
            .ToArray(),
        Teleports = Teleports
            .Select(t => t with { X = Round(t.X), Z = Round(t.Z), Y = RoundHeight(t.Y) })
            .OrderBy(t => t.Id, StringComparer.Ordinal)
            .ToArray(),
        Regions = Regions
            .Select(r => r with { Polygon = r.Polygon.Select(RoundVec).ToArray() })
            .OrderBy(r => r.Id, StringComparer.Ordinal)
            .ToArray(),
        NavMesh = NavMesh
            .Select(n => n with { Polygon = n.Polygon.Select(RoundVec).ToArray() })
            .OrderBy(n => n.Id, StringComparer.Ordinal)
            .ToArray(),
        Sources = Sources.OrderBy(s => s.Path, StringComparer.Ordinal).ToArray(),
    };

    public static double Round(double value) => Math.Round(value, CoordinateDigits, MidpointRounding.AwayFromZero);

    public static Vec2 RoundVec(Vec2 v) => new(Round(v.X), Round(v.Y));

    /// <summary>高度也按同一精度取整；没有高度就保持 null（不写进文件）。</summary>
    public static double? RoundHeight(double? value) => value is { } v ? Round(v) : null;

    /// <summary>所有几何的外接框；空数据返回 <see cref="RectI.Empty"/> 之外的全零框。</summary>
    public Bounds Bounds()
    {
        var minX = double.PositiveInfinity;
        var minZ = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var maxZ = double.NegativeInfinity;

        void Take(double x, double z)
        {
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (z < minZ) minZ = z;
            if (z > maxZ) maxZ = z;
        }

        foreach (var p in Points) Take(p.X, p.Z);
        foreach (var t in Teleports) Take(t.X, t.Z);
        foreach (var v in Regions.SelectMany(r => r.Polygon)) Take(v.X, v.Y);
        foreach (var v in NavMesh.SelectMany(n => n.Polygon)) Take(v.X, v.Y);
        return minX > maxX ? default : new Bounds(minX, minZ, maxX, maxZ);
    }

    public MapPoint? FindPoint(string id) => Points.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    public MapTeleport? FindTeleport(string id) => Teleports.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));

    /// <summary>确定性序列化：缩进 2 空格、键顺序固定、坐标已定精度、LF 换行、结尾一个换行。</summary>
    public JsonObject ToJson()
    {
        var bounds = Bounds();
        var points = new JsonArray();
        foreach (var p in Points)
        {
            var node = new JsonObject
            {
                ["id"] = p.Id,
                ["kind"] = ToName(p.Kind),
                ["x"] = p.X,
                ["z"] = p.Z,
            };
            if (!string.IsNullOrEmpty(p.Label)) node["label"] = p.Label;
            if (p.Y is { } py) node["y"] = py;
            points.Add(node);
        }

        var teleports = new JsonArray();
        foreach (var t in Teleports)
        {
            var node = new JsonObject
            {
                ["id"] = t.Id,
                ["pointId"] = t.PointId,
                ["x"] = t.X,
                ["z"] = t.Z,
            };
            if (!string.IsNullOrEmpty(t.Name)) node["name"] = t.Name;
            if (t.Y is { } ty) node["y"] = ty;
            teleports.Add(node);
        }

        var regions = new JsonArray();
        foreach (var r in Regions) regions.Add(PolygonNode(r.Id, ToName(r.Tag), r.Polygon));

        var nav = new JsonArray();
        foreach (var n in NavMesh) nav.Add(PolygonNode(n.Id, ToName(n.Tag), n.Polygon));

        var sources = new JsonArray();
        foreach (var s in Sources)
        {
            sources.Add(new JsonObject { ["path"] = s.Path, ["sha256"] = s.Sha256, ["bytes"] = s.Bytes });
        }

        return new JsonObject
        {
            ["schema"] = SchemaVersion,
            ["map"] = MapId,
            ["name"] = Name,
            ["source"] = Source,
            ["bounds"] = new JsonObject
            {
                ["minX"] = bounds.MinX,
                ["minZ"] = bounds.MinZ,
                ["maxX"] = bounds.MaxX,
                ["maxZ"] = bounds.MaxZ,
            },
            ["points"] = points,
            ["teleports"] = teleports,
            ["regions"] = regions,
            ["navmesh"] = nav,
            ["sources"] = sources,
        };
    }

    /// <summary>产物文本。写入磁盘的永远是这一份字节，测试也用它比对两次导入。</summary>
    public string ToJsonText()
    {
        // 中文标签按原样写出（默认编码器会转成 \uXXXX），数据文件给人看，越直白越好。
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        var text = ToJson().ToJsonString(options);
        return text.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    public byte[] ToJsonBytes() => Encoding.UTF8.GetBytes(ToJsonText());

    public string Sha256Hex() => Convert.ToHexStringLower(SHA256.HashData(ToJsonBytes()));

    private static JsonObject PolygonNode(string id, string kind, IReadOnlyList<Vec2> polygon)
    {
        var ring = new JsonArray();
        foreach (var v in polygon) ring.Add(new JsonArray(v.X, v.Y));
        return new JsonObject { ["id"] = id, ["kind"] = kind, ["polygon"] = ring };
    }

    /// <summary>
    /// 从产物 JSON 读回。字段缺失/类型不对一律抛 <see cref="MapSourceException"/>，
    /// 带上文件名级别的错误码，方便导入与断言共用同一套失败说法。
    /// </summary>
    public static MapPackage Parse(string json, string origin = "package")
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new MapSourceException("bad-json", origin, ex.Message);
        }

        if (root is not JsonObject obj) throw new MapSourceException("bad-json", origin, "根不是对象");

        var schema = ReadInt(obj, "schema", origin);
        if (schema != SchemaVersion)
        {
            throw new MapSourceException("schema-unsupported", origin,
                $"schema={schema}，本程序只认 {SchemaVersion}");
        }

        var points = new List<MapPoint>();
        foreach (var item in ReadArray(obj, "points", origin))
        {
            var node = item as JsonObject ?? throw new MapSourceException("bad-json", origin, "points 里有非对象");
            if (!TryParsePointKind(ReadString(node, "kind", origin), out var kind))
            {
                throw new MapSourceException("unknown-kind", origin, $"点位 {ReadString(node, "id", origin)} 的 kind");
            }

            points.Add(new MapPoint(
                ReadString(node, "id", origin),
                kind,
                ReadDouble(node, "x", origin),
                ReadDouble(node, "z", origin),
                ReadOptionalString(node, "label"),
                ReadOptionalNumber(node, "y")));
        }

        var teleports = new List<MapTeleport>();
        foreach (var item in ReadArray(obj, "teleports", origin))
        {
            var node = item as JsonObject ?? throw new MapSourceException("bad-json", origin, "teleports 里有非对象");
            teleports.Add(new MapTeleport(
                ReadString(node, "id", origin),
                ReadString(node, "pointId", origin),
                ReadDouble(node, "x", origin),
                ReadDouble(node, "z", origin),
                ReadOptionalString(node, "name"),
                ReadOptionalNumber(node, "y")));
        }

        var regions = ReadPolygons(obj, "regions", origin)
            .Select(p => new MapRegion(p.Id, p.Tag, p.Polygon)).ToList();
        var nav = ReadPolygons(obj, "navmesh", origin)
            .Select(p => new MapNavPolygon(p.Id, p.Tag, p.Polygon)).ToList();

        var sources = new List<MapSourceFile>();
        foreach (var item in ReadArray(obj, "sources", origin))
        {
            var node = item as JsonObject ?? throw new MapSourceException("bad-json", origin, "sources 里有非对象");
            sources.Add(new MapSourceFile(
                ReadString(node, "path", origin),
                ReadString(node, "sha256", origin),
                (long)ReadDouble(node, "bytes", origin)));
        }

        return new MapPackage(
            ReadString(obj, "map", origin),
            ReadString(obj, "name", origin),
            ReadString(obj, "source", origin),
            points, teleports, regions, nav, sources).Normalize();
    }

    private static IEnumerable<(string Id, MapRegionTag Tag, IReadOnlyList<Vec2> Polygon)> ReadPolygons(
        JsonObject obj, string property, string origin)
    {
        foreach (var item in ReadArray(obj, property, origin))
        {
            var node = item as JsonObject ?? throw new MapSourceException("bad-json", origin, $"{property} 里有非对象");
            if (!TryParseRegionTag(ReadString(node, "kind", origin), out var tag))
            {
                throw new MapSourceException("unknown-kind", origin, $"{property} 里 {ReadString(node, "id", origin)} 的 kind");
            }

            var ring = new List<Vec2>();
            foreach (var pair in ReadArray(node, "polygon", origin))
            {
                if (pair is not JsonArray arr || arr.Count != 2)
                {
                    throw new MapSourceException("bad-json", origin, $"{property} 的多边形点不是 [x,z]");
                }

                ring.Add(new Vec2(arr[0]!.GetValue<double>(), arr[1]!.GetValue<double>()));
            }

            yield return (ReadString(node, "id", origin), tag, ring);
        }
    }

    private static JsonArray ReadArray(JsonObject obj, string property, string origin) =>
        obj[property] as JsonArray ?? throw new MapSourceException("bad-json", origin, $"缺数组 {property}");

    private static string ReadString(JsonObject obj, string property, string origin) =>
        obj[property]?.GetValue<string>() is { Length: > 0 } text
            ? text
            : throw new MapSourceException("bad-json", origin, $"缺字符串 {property}");

    private static string? ReadOptionalString(JsonObject obj, string property) =>
        obj[property] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static double? ReadOptionalNumber(JsonObject obj, string property) =>
        obj[property] is JsonValue value && value.TryGetValue<double>(out var number) ? number : null;

    private static double ReadDouble(JsonObject obj, string property, string origin) =>
        obj[property] is JsonValue value && value.TryGetValue<double>(out var number)
            ? number
            : throw new MapSourceException("bad-json", origin, $"缺数字 {property}");

    private static int ReadInt(JsonObject obj, string property, string origin) =>
        obj[property] is JsonValue value && value.TryGetValue<int>(out var number)
            ? number
            : throw new MapSourceException("bad-json", origin, $"缺整数 {property}");

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture,
            $"{MapId}({Name}) 点位 {Points.Count} / 传送 {Teleports.Count} / 区域 {Regions.Count} / 导航多边形 {NavMesh.Count}");
}

/// <summary>世界坐标外接框（米）。</summary>
public readonly record struct Bounds(double MinX, double MinZ, double MaxX, double MaxZ)
{
    public double Width => MaxX - MinX;
    public double Height => MaxZ - MinZ;
    public Vec2 Center => new((MinX + MaxX) / 2, (MinZ + MaxZ) / 2);
    public bool Contains(Vec2 p) => p.X >= MinX && p.X <= MaxX && p.Y >= MinZ && p.Y <= MaxZ;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"[{MinX:0.###},{MinZ:0.###} → {MaxX:0.###},{MaxZ:0.###}] {Width:0.#}x{Height:0.#}m");
}

/// <summary>
/// 源数据/产物的读取失败。<see cref="Code"/> 是给用户和断言看的稳定说法（如 <c>duplicate-id</c>），
/// 不要把 .NET 异常消息当成判据。
/// </summary>
public sealed class MapSourceException(string code, string origin, string detail)
    : Exception($"{code}:{origin}: {detail}")
{
    public string Code { get; } = code;

    public string Origin { get; } = origin;

    public string Detail { get; } = detail;
}
