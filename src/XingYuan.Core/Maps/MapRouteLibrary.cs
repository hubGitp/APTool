using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XingYuan.Core.Maps;

/// <summary>内置路线里的一段：段名 + 颜色 + 起点下标 + 该段的访问顺序（点位 id）。</summary>
public sealed record MapRouteSegment(
    string Name,
    string Color,
    int Start,
    IReadOnlyList<string> Order);

/// <summary>内置路线在某一张图上的落点：全部站点 id + 分段顺序。坐标由展示层的同 id 点位提供。</summary>
public sealed record MapRouteMap(
    string MapId,
    IReadOnlyList<string> Markers,
    IReadOnlyList<MapRouteSegment> Segs);

/// <summary>
/// 一条内置路线（随地图包发布的 <c>routes.json</c>）：每张图上的点数、站点与分段顺序。
/// 只存 id 不存坐标，界面靠展示层按 id 取名字与世界坐标。
/// </summary>
public sealed record MapBuiltinRoute(
    string Key,
    string Name,
    string Color,
    string? Icon,
    string? Desc,
    IReadOnlyDictionary<string, int> Counts,
    IReadOnlyDictionary<string, MapRouteMap> Maps)
{
    private static readonly IReadOnlyList<string> NoMarkers = Array.Empty<string>();
    private static readonly IReadOnlyList<MapRouteSegment> NoSegs = Array.Empty<MapRouteSegment>();

    /// <summary>所有地图上的站点数之和：列表行与详情头部都用它。</summary>
    public int TotalCount { get; } = Counts is null ? 0 : Counts.Values.Sum();

    /// <summary>
    /// 这张图上有没有这条路线：有点位数据，或者 counts 里报了点数（只给点数没给 markers 的包也算有）。
    /// 两者都没有就当这张图没有它，列表里不占位置。
    /// </summary>
    public bool HasMap(string mapId)
    {
        if (string.IsNullOrEmpty(mapId))
        {
            return false;
        }

        if (Maps is not null && Maps.TryGetValue(mapId, out var map) && map.Markers.Count > 0)
        {
            return true;
        }

        return Counts is not null && Counts.TryGetValue(mapId, out var count) && count > 0;
    }

    /// <summary>这张图上的全部站点 id；没有这张图返回空表，绝不返回 null。</summary>
    public IReadOnlyList<string> MarkersOf(string mapId) =>
        !string.IsNullOrEmpty(mapId) && Maps is not null && Maps.TryGetValue(mapId, out var map)
            ? map.Markers
            : NoMarkers;

    /// <summary>这张图上的分段；没有这张图返回空表。</summary>
    public IReadOnlyList<MapRouteSegment> SegsOf(string mapId) =>
        !string.IsNullOrEmpty(mapId) && Maps is not null && Maps.TryGetValue(mapId, out var map)
            ? map.Segs
            : NoSegs;
}

/// <summary>
/// 内置路线库：读地图包根目录下的 <c>routes.json</c>，按当前地图过滤给界面用。
/// 文件缺失、坏 JSON、缺字段一律降级成空表（界面显示空提示），绝不抛异常打断地图页。
/// </summary>
public static class MapRouteLibrary
{
    /// <summary>文件名（放在地图产物根目录，与地图包同级）。</summary>
    public const string FileName = "routes.json";

    /// <summary>当前支持的 schema 版本。</summary>
    public const int SchemaVersion = 1;

    /// <summary>读地图包根下的 routes.json；读不到或解析不了都是空表。</summary>
    public static IReadOnlyList<MapBuiltinRoute> Load(string mapRoot)
    {
        if (string.IsNullOrWhiteSpace(mapRoot))
        {
            return Array.Empty<MapBuiltinRoute>();
        }

        var path = Path.Combine(mapRoot, FileName);
        string text;
        try
        {
            if (!File.Exists(path))
            {
                return Array.Empty<MapBuiltinRoute>();
            }

            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Array.Empty<MapBuiltinRoute>();
        }

        return Parse(text);
    }

    /// <summary>解析 routes.json 文本：每一条各自容错，坏的那条丢掉，其余照常可用。</summary>
    public static IReadOnlyList<MapBuiltinRoute> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<MapBuiltinRoute>();
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return Array.Empty<MapBuiltinRoute>();
        }

        // 顶层必须是带 routes 数组的对象；缺字段当空表，不是错误。
        if (node is not JsonObject root || root["routes"] is not JsonArray list)
        {
            return Array.Empty<MapBuiltinRoute>();
        }

        var routes = new List<MapBuiltinRoute>(list.Count);
        foreach (var item in list)
        {
            if (item is not JsonObject obj)
            {
                continue;
            }

            var route = ParseRoute(obj);
            if (route is not null)
            {
                routes.Add(route);
            }
        }

        return routes;
    }

    /// <summary>按地图过滤：只留这张图上有站点的路线，顺序保持文件里的顺序。</summary>
    public static IReadOnlyList<MapBuiltinRoute> ForMap(IReadOnlyList<MapBuiltinRoute> routes, string mapId)
    {
        if (routes is null || routes.Count == 0 || string.IsNullOrEmpty(mapId))
        {
            return Array.Empty<MapBuiltinRoute>();
        }

        var kept = new List<MapBuiltinRoute>(routes.Count);
        foreach (var route in routes)
        {
            if (route is not null && route.HasMap(mapId))
            {
                kept.Add(route);
            }
        }

        return kept;
    }

    private static MapBuiltinRoute? ParseRoute(JsonObject obj)
    {
        // key 只在同一次运行内用来认「选中的是哪条」，缺了就用名字兜底；两者都没有则认不出，丢掉。
        var key = ReadId(obj["key"]) is { Length: > 0 } rawKey
            ? rawKey
            : ReadText(obj["name"]) ?? string.Empty;
        if (key.Length == 0)
        {
            return null;
        }

        var name = ReadText(obj["name"]) is { Length: > 0 } rawName ? rawName : key;

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        if (obj["counts"] is JsonObject countObject)
        {
            foreach (var pair in countObject)
            {
                var mapId = pair.Key.Trim();
                var count = ReadInt(pair.Value);
                if (mapId.Length > 0 && count > 0)
                {
                    counts[mapId] = count;
                }
            }
        }

        var maps = new Dictionary<string, MapRouteMap>(StringComparer.Ordinal);
        if (obj["maps"] is JsonObject mapObject)
        {
            foreach (var pair in mapObject)
            {
                var mapId = pair.Key.Trim();
                if (mapId.Length == 0 || pair.Value is not JsonObject mapValue)
                {
                    continue;
                }

                maps[mapId] = ParseMap(mapId, mapValue);
            }
        }

        // 哪张图都没点：等于空路线，不占列表位置。
        if (counts.Count == 0 && maps.Count == 0)
        {
            return null;
        }

        return new MapBuiltinRoute(
            key,
            name,
            ReadText(obj["color"]) ?? string.Empty,
            ReadText(obj["icon"]),
            ReadText(obj["desc"]),
            counts,
            maps);
    }

    private static MapRouteMap ParseMap(string mapId, JsonObject obj)
    {
        var markers = new List<string>();
        if (obj["markers"] is JsonArray markerArray)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in markerArray)
            {
                var id = ReadId(item);
                // 同一张图里重复的 id 只留一份，免得详情里同一站出现两次。
                if (id is null || id.Length == 0 || !seen.Add(id))
                {
                    continue;
                }

                markers.Add(id);
            }
        }

        var segs = new List<MapRouteSegment>();
        if (obj["segs"] is JsonArray segArray)
        {
            foreach (var item in segArray)
            {
                if (item is not JsonObject seg)
                {
                    continue;
                }

                var order = new List<string>();
                if (seg["order"] is JsonArray orderArray)
                {
                    foreach (var idNode in orderArray)
                    {
                        var id = ReadId(idNode);
                        if (id is not null && id.Length > 0)
                        {
                            order.Add(id);
                        }
                    }
                }

                // 缺 order 的段当空段：详情里显示「0 站」，点它不会把镜头带偏。
                segs.Add(new MapRouteSegment(
                    ReadText(seg["name"]) ?? string.Empty,
                    ReadText(seg["color"]) ?? string.Empty,
                    ReadInt(seg["start"]),
                    order));
            }
        }

        return new MapRouteMap(mapId, markers, segs);
    }

    /// <summary>点位 id 统一按字符串处理：源里写成数字也认（100 与 "100" 是同一个 id）。</summary>
    private static string? ReadId(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<string>(out var text))
        {
            return text.Trim();
        }

        if (value.TryGetValue<long>(out var number))
        {
            return number.ToString(CultureInfo.InvariantCulture);
        }

        if (value.TryGetValue<double>(out var real) && double.IsFinite(real))
        {
            return real.ToString("0.############", CultureInfo.InvariantCulture);
        }

        return null;
    }

    private static string? ReadText(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)
            ? text.Trim()
            : null;

    private static int ReadInt(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return 0;
        }

        if (value.TryGetValue<int>(out var number))
        {
            return number;
        }

        if (value.TryGetValue<double>(out var real) && double.IsFinite(real))
        {
            return (int)Math.Round(real, MidpointRounding.AwayFromZero);
        }

        if (value.TryGetValue<string>(out var text)
            && int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return 0;
    }
}
