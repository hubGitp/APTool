using System.Text.Json.Nodes;

namespace XingYuan.Core.Maps;

/// <summary>一次自采校正：把 <see cref="Id"/> 这条点位平移 (Dx, Dz) 米。</summary>
public sealed record CorrectionAdjust(string Id, double Dx, double Dz);

/// <summary>
/// 自采校正文件（<c>data/map/corrections/&lt;mapId&gt;.json</c>）：
/// <code>
/// {"schema":1,"map":"xx",
///  "remove":["res-3"],
///  "adjust":[{"id":"res-1","dx":0.5,"dz":-0.25}],
///  "add":[{"id":"res-9","kind":"resource","x":10,"z":20,"label":"树"}]}
/// </code>
/// 为什么要有它：导入产物是纯函数结果，源数据一旦进了仓库就不该为了「机器上看着偏了 30cm」去改源文件、
/// 更不该手改产物。校正单独一层，可 review、可回滚，删掉文件就回到源数据的原始位置。
/// </summary>
public sealed record MapCorrection(
    string MapId,
    IReadOnlyList<string> Remove,
    IReadOnlyList<CorrectionAdjust> Adjust,
    IReadOnlyList<MapPoint> Add)
{
    public const string DirectoryName = "corrections";
    public const int SchemaVersion = 1;

    public static MapCorrection None(string mapId) => new(mapId, [], [], []);

    public bool IsEmpty => Remove.Count == 0 && Adjust.Count == 0 && Add.Count == 0;

    /// <summary>读校正文件；文件不存在返回 <see cref="None"/>（校正可选，不是必需品）。</summary>
    public static MapCorrection LoadOrNone(string correctionsRoot, string mapId)
    {
        var path = Path.Combine(correctionsRoot, mapId + ".json");
        return File.Exists(path) ? Load(path, mapId) : None(mapId);
    }

    public static MapCorrection Load(string path, string expectedMapId)
    {
        var origin = Path.GetFileName(path);
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(File.ReadAllText(path));
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new MapSourceException("bad-json", origin, ex.Message);
        }

        if (root is not JsonObject obj) throw new MapSourceException("bad-json", origin, "根不是对象");
        if (obj["schema"] is not JsonValue schemaNode || !schemaNode.TryGetValue<int>(out var schema) || schema != SchemaVersion)
        {
            throw new MapSourceException("schema-unsupported", origin, $"schema 只认 {SchemaVersion}");
        }

        var mapId = obj["map"]?.GetValue<string>()
                    ?? throw new MapSourceException("bad-json", origin, "缺字符串 map");
        if (!string.Equals(mapId, expectedMapId, StringComparison.Ordinal))
        {
            throw new MapSourceException("map-id-mismatch", origin, $"map={mapId}，期望 {expectedMapId}");
        }

        var remove = new List<string>();
        if (obj["remove"] is JsonArray removeArray)
        {
            foreach (var item in removeArray)
            {
                remove.Add(item?.GetValue<string>()
                           ?? throw new MapSourceException("bad-json", origin, "remove 里有非字符串"));
            }
        }

        var adjust = new List<CorrectionAdjust>();
        if (obj["adjust"] is JsonArray adjustArray)
        {
            foreach (var item in adjustArray)
            {
                var node = item as JsonObject ?? throw new MapSourceException("bad-json", origin, "adjust 里有非对象");
                adjust.Add(new CorrectionAdjust(
                    node["id"]?.GetValue<string>() ?? throw new MapSourceException("bad-json", origin, "adjust 缺 id"),
                    Number(node, "dx", origin),
                    Number(node, "dz", origin)));
            }
        }

        var add = new List<MapPoint>();
        if (obj["add"] is JsonArray addArray)
        {
            foreach (var item in addArray)
            {
                var node = item as JsonObject ?? throw new MapSourceException("bad-json", origin, "add 里有非对象");
                var id = node["id"]?.GetValue<string>() ?? throw new MapSourceException("bad-json", origin, "add 缺 id");
                if (!MapPackage.TryParsePointKind(node["kind"]?.GetValue<string>(), out var kind))
                {
                    throw new MapSourceException("unknown-kind", origin, $"add 里 {id} 的 kind 不认识");
                }

                add.Add(new MapPoint(id, kind, Number(node, "x", origin), Number(node, "z", origin),
                    node["label"]?.GetValue<string>()));
            }
        }

        return new MapCorrection(mapId, remove, adjust, add);
    }

    /// <summary>
    /// 把校正套到源包上：先删、再挪、再加。任一校正指向不存在的点位就直接失败——
    /// 悄悄忽略会让"我以为校正了"变成最难查的一类偏差。
    /// </summary>
    public MapPackage Apply(MapPackage package)
    {
        if (IsEmpty) return package;

        var byId = package.Points.ToDictionary(p => p.Id, StringComparer.Ordinal);

        foreach (var id in Remove)
        {
            if (!byId.Remove(id))
            {
                throw new MapSourceException("correction-unknown-id", MapId, $"remove 指向不存在的点位 {id}");
            }
        }

        foreach (var adjust in Adjust)
        {
            if (!byId.TryGetValue(adjust.Id, out var point))
            {
                throw new MapSourceException("correction-unknown-id", MapId, $"adjust 指向不存在的点位 {adjust.Id}");
            }

            // 修正量也要落到三位小数：否则同一份源数据加同一条修正会产出不同字节。
            byId[adjust.Id] = point with
            {
                X = MapPackage.Round(point.X + adjust.Dx),
                Z = MapPackage.Round(point.Z + adjust.Dz),
            };
        }

        foreach (var point in Add)
        {
            if (!byId.TryAdd(point.Id, point with { X = MapPackage.Round(point.X), Z = MapPackage.Round(point.Z) }))
            {
                throw new MapSourceException("correction-duplicate-add", MapId, $"add 的 id {point.Id} 已存在");
            }
        }

        return package with { Points = byId.Values.ToArray() };
    }

    private static double Number(JsonObject node, string property, string origin) =>
        node[property] is JsonValue value && value.TryGetValue<double>(out var number)
            ? number
            : throw new MapSourceException("bad-json", origin, $"缺数字 {property}");
}
