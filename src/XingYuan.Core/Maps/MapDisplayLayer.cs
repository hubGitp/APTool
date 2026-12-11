using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XingYuan.Core.Maps;

/// <summary>展示层分类（含一层子分类）。只用来筛点和显示，不参与传送判定。</summary>
/// <summary>展示层分类（三层：分类 → 子分类 → 细项）。只用来筛点和显示，不参与传送判定。</summary>
public sealed record MapDisplayCategory(
    int Id,
    string Name,
    string? Icon,
    IReadOnlyList<MapDisplayCategory> Subs,
    IReadOnlyList<MapDisplayCategory> Items)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Id} {Name} ({Subs.Count})");
}

/// <summary>
/// 展示层点位：地图包（米制，给执行器用）之外的第二套数据，专供画布与列表使用。
/// <see cref="X"/>/<see cref="Y"/> 是底图像素（原点左上、y 朝下），<see cref="WorldX"/>/<see cref="WorldZ"/>
/// 是同一张图上的米制世界坐标。<see cref="Id"/> 与地图包里的点位 id 是同一个字符串，两张表按 id 对齐。
/// </summary>
public sealed record MapDisplayMarker(
    string Id,
    int Category,
    int Sub,
    string Name,
    double X,
    double Y,
    double WorldX,
    double WorldZ,
    string? Icon = null,
    string? Note = null,
    string? Sid = null,
    double? Wy = null,
    int Item = 0)
{
    /// <summary>名称或 id 是否命中关键词（空关键词一律命中）。</summary>
    public bool Matches(string? query) =>
        string.IsNullOrWhiteSpace(query)
        || Name.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)
        || Id.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase);

    public override string ToString() => string.Create(
        CultureInfo.InvariantCulture, $"{Id} {Name} ({X:0.#},{Y:0.#})");
}

/// <summary>
/// 一张地图的展示层数据：瓦片规格 + 分类树 + 全部点位。
/// 与地图包分开放：地图包是执行器吃的米制数据，这里是画布吃的像素数据，两者用点位 id 对齐。
/// </summary>
public sealed record MapDisplayLayer(
    string MapId,
    string Name,
    int Size,
    MapTileSet? Tiles,
    IReadOnlyList<MapDisplayCategory> Categories,
    IReadOnlyList<MapDisplayMarker> Markers)
{
    public const int SchemaVersion = 1;

    /// <summary>底图像素边长；没有瓦片时退回 0。</summary>
    public int PixelSize => Size > 0 ? Size : Tiles?.MapSizeAt(0) ?? 0;

    public MapDisplayCategory? CategoryOf(int id) => Categories.FirstOrDefault(c => c.Id == id);

    /// <summary>「分类·子分类·细项」这样的层级名，缺失时逐级退回。</summary>
    public string CategoryPath(MapDisplayMarker marker)
    {
        var category = CategoryOf(marker.Category);
        if (category is null)
        {
            return string.Empty;
        }

        var sub = category.Subs.FirstOrDefault(s => s.Id == marker.Sub);
        if (sub is null)
        {
            return category.Name;
        }

        var leaf = sub.Items.FirstOrDefault(i => i.Id == marker.Item);
        return leaf is null ? $"{category.Name}·{sub.Name}" : $"{category.Name}·{sub.Name}·{leaf.Name}";
    }

    /// <summary>按分类（null = 全部）与关键词筛点；顺序保持入库顺序，不重排。</summary>
    public IEnumerable<MapDisplayMarker> Filter(int? category, string? query) =>
        Markers.Where(m => category is null || m.Category == category).Where(m => m.Matches(query));

    public MapDisplayMarker? FindMarker(string id) =>
        Markers.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.Ordinal));

    /// <summary>每个分类的点数，用于筛选条上标数字。</summary>
    public IReadOnlyDictionary<int, int> CountByCategory()
    {
        var counts = new Dictionary<int, int>();
        foreach (var marker in Markers)
        {
            counts[marker.Category] = counts.GetValueOrDefault(marker.Category) + 1;
        }

        return counts;
    }

    public JsonObject ToJson()
    {
        var markers = new JsonArray();
        foreach (var marker in Markers)
        {
            var node = new JsonObject
            {
                ["id"] = marker.Id,
                ["cat"] = marker.Category,
                ["sub"] = marker.Sub,
                ["name"] = marker.Name,
                ["x"] = MapPackage.Round(marker.X),
                ["y"] = MapPackage.Round(marker.Y),
                ["wx"] = MapPackage.Round(marker.WorldX),
                ["wz"] = MapPackage.Round(marker.WorldZ),
            };

            if (marker.Item > 0)
            {
                node["it"] = marker.Item;
            }
            if (!string.IsNullOrEmpty(marker.Icon))
            {
                node["icon"] = marker.Icon;
            }

            if (!string.IsNullOrEmpty(marker.Note))
            {
                node["note"] = marker.Note;
            }

            if (!string.IsNullOrEmpty(marker.Sid))
            {
                node["sid"] = marker.Sid;
            }

            if (marker.Wy is { } wy)
            {
                node["wy"] = MapPackage.Round(wy);
            }

            markers.Add(node);
        }

        var categories = new JsonArray();
        foreach (var category in Categories)
        {
            var subs = new JsonArray();
            foreach (var sub in category.Subs)
            {
                var subNode = new JsonObject { ["id"] = sub.Id, ["name"] = sub.Name, ["icon"] = sub.Icon };
                if (sub.Items.Count > 0)
                {
                    var leaves = new JsonArray();
                    foreach (var leaf in sub.Items)
                    {
                        leaves.Add(new JsonObject { ["id"] = leaf.Id, ["name"] = leaf.Name, ["icon"] = leaf.Icon });
                    }

                    subNode["items"] = leaves;
                }

                subs.Add(subNode);
            }

            categories.Add(new JsonObject
            {
                ["id"] = category.Id,
                ["name"] = category.Name,
                ["icon"] = category.Icon,
                ["subs"] = subs,
            });
        }

        var root = new JsonObject
        {
            ["schema"] = SchemaVersion,
            ["map"] = MapId,
            ["name"] = Name,
            ["size"] = PixelSize,
            ["tiles"] = Tiles?.ToJson(),
            ["categories"] = categories,
            ["markers"] = markers,
        };
        return root;
    }

    public string ToJsonText() => ToJson().ToJsonString(new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    }).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

    public byte[] ToJsonBytes() => Encoding.UTF8.GetBytes(ToJsonText());

    public string Sha256Hex() => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(ToJsonBytes()));

    /// <summary>解析展示层文件；结构不对就抛 <see cref="MapSourceException"/>，不吞错。</summary>
    public static MapDisplayLayer Parse(string json, string origin = "display")
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new MapSourceException("bad-json", origin, ex.Message);
        }

        if (node is not JsonObject root)
        {
            throw new MapSourceException("bad-json", origin, "根节点不是对象");
        }

        var schema = root["schema"] is JsonValue schemaValue && schemaValue.TryGetValue<int>(out var value)
            ? value
            : SchemaVersion;
        if (schema != SchemaVersion)
        {
            throw new MapSourceException("schema-unsupported", origin, $"schema={schema}");
        }

        var mapId = ReadString(root, "map", origin);
        var name = ReadString(root, "name", origin);
        var size = root["size"] is JsonValue sizeValue && sizeValue.TryGetValue<int>(out var sizeInt) ? sizeInt : 0;

        MapTileSet.TryParse(root["tiles"], out var tiles, out _);

        var categories = new List<MapDisplayCategory>();
        foreach (var item in ReadArray(root, "categories", origin))
        {
            if (item is not JsonObject category)
            {
                throw new MapSourceException("bad-json", origin, "categories 里有非对象项");
            }

            var subs = new List<MapDisplayCategory>();
            foreach (var subItem in ReadArray(category, "subs", origin))
            {
                if (subItem is not JsonObject sub)
                {
                    throw new MapSourceException("bad-json", origin, "subs 里有非对象项");
                }

                var leaves = new List<MapDisplayCategory>();
                foreach (var leafItem in ReadOptionalArray(sub, "items", origin))
                {
                    if (leafItem is not JsonObject leaf)
                    {
                        throw new MapSourceException("bad-json", origin, "items 里有非对象项");
                    }

                    leaves.Add(new MapDisplayCategory(
                        ReadInt(leaf, "id", origin), ReadString(leaf, "name", origin), ReadOptionalString(leaf, "icon"), [], []));
                }

                subs.Add(new MapDisplayCategory(
                    ReadInt(sub, "id", origin), ReadString(sub, "name", origin), ReadOptionalString(sub, "icon"), [], leaves));
            }

            categories.Add(new MapDisplayCategory(
                ReadInt(category, "id", origin),
                ReadString(category, "name", origin),
                ReadOptionalString(category, "icon"),
                subs,
                []));
        }

        var markers = new List<MapDisplayMarker>();
        foreach (var item in ReadArray(root, "markers", origin))
        {
            if (item is not JsonObject marker)
            {
                throw new MapSourceException("bad-json", origin, "markers 里有非对象项");
            }

            markers.Add(new MapDisplayMarker(
                ReadString(marker, "id", origin),
                ReadInt(marker, "cat", origin),
                marker["sub"] is null ? 0 : ReadInt(marker, "sub", origin),
                ReadString(marker, "name", origin),
                ReadDouble(marker, "x", origin),
                ReadDouble(marker, "y", origin),
                marker["wx"] is null ? 0 : ReadDouble(marker, "wx", origin),
                marker["wz"] is null ? 0 : ReadDouble(marker, "wz", origin),
                ReadOptionalString(marker, "icon"),
                ReadOptionalString(marker, "note"),
                ReadOptionalString(marker, "sid"),
                ReadOptionalDouble(marker, "wy"),
                marker["it"] is null ? 0 : ReadInt(marker, "it", origin)));
        }

        return new MapDisplayLayer(mapId, name, size, tiles is { IsValid: true } ? tiles : null, categories, markers);
    }

    private static JsonArray ReadArray(JsonObject obj, string key, string origin) =>
        obj[key] as JsonArray ?? throw new MapSourceException("bad-json", origin, $"{key} 不是数组");

    /// <summary>可选数组：缺字段当空表，写了但不是数组才算坏数据。</summary>
    private static JsonArray ReadOptionalArray(JsonObject obj, string key, string origin) =>
        obj[key] is null ? [] : obj[key] as JsonArray ?? throw new MapSourceException("bad-json", origin, $"{key} 不是数组");

    private static string ReadString(JsonObject obj, string key, string origin) =>
        ReadOptionalString(obj, key) ?? throw new MapSourceException("bad-json", origin, $"缺 {key}");

    private static string? ReadOptionalString(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static double? ReadOptionalDouble(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue<double>(out var number) ? number : null;

    private static int ReadInt(JsonObject obj, string key, string origin)
    {
        if (obj[key] is JsonValue value)
        {
            if (value.TryGetValue<int>(out var number))
            {
                return number;
            }

            if (value.TryGetValue<double>(out var real))
            {
                return (int)Math.Round(real);
            }
        }

        throw new MapSourceException("bad-json", origin, $"{key} 不是整数");
    }

    private static double ReadDouble(JsonObject obj, string key, string origin)
    {
        if (obj[key] is JsonValue value)
        {
            if (value.TryGetValue<double>(out var real))
            {
                return real;
            }

            if (value.TryGetValue<int>(out var number))
            {
                return number;
            }
        }

        throw new MapSourceException("bad-json", origin, $"{key} 不是数字");
    }
}
