using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XingYuan.Core.Maps;

/// <summary>
/// 站点快照（格式 apmap/3）里的点位高度索引：<c>sid → (wx, wy, wz)</c>。
/// 快照是列式的：<c>spots[类型] = { "$col": [列名...], "c": [[该列所有行的值]...] }</c>，
/// 行数取最长一列，因此缺列（比如 mark 没有 wy）与缺行都得按 null 处理。
/// 外部 <c>maps/&lt;id&gt;.json</c> 把 wy 丢了，这里按 sid 把高度补回来，并用 wx/wz 做容差校验。
/// </summary>
internal sealed class MapSiteSnapshot
{
    /// <summary>关联键所在列名。</summary>
    public const string SidColumn = "sid";

    /// <summary>坐标校验容差（米）：站点与导出的数据都是 1～2 位小数，0.5 米足够抓出真正错位。</summary>
    public const double CoordinateTolerance = 0.5;

    private readonly Dictionary<string, SiteSpot> _spots;

    private MapSiteSnapshot(Dictionary<string, SiteSpot> spots) => _spots = spots;

    /// <summary>没有快照时的空索引：所有点位都会落成「高度未知」。</summary>
    public static MapSiteSnapshot Empty { get; } = new(new Dictionary<string, SiteSpot>(StringComparer.Ordinal));

    /// <summary>快照里认得的点位条数（sanity check 用）。</summary>
    public int Count => _spots.Count;

    /// <summary>快照里带高度的条数。</summary>
    public int HeightCount => _spots.Values.Count(spot => spot.WorldY is not null);

    public bool TryGet(string? sid, out SiteSpot spot)
    {
        if (string.IsNullOrEmpty(sid))
        {
            spot = default;
            return false;
        }

        return _spots.TryGetValue(sid, out spot);
    }

    /// <summary>
    /// 用展示层的 sid 关联高度：sid 命中且 wx/wz 都在容差内才采纳，坐标不一致记 <see cref="SiteMatch.Coordinate"/>。
    /// </summary>
    public SiteMatch Match(string? sid, double worldX, double worldZ, out double? height)
    {
        height = null;
        if (!TryGet(sid, out var spot)) return SiteMatch.None;

        if (Math.Abs(spot.WorldX - worldX) > CoordinateTolerance || Math.Abs(spot.WorldZ - worldZ) > CoordinateTolerance)
        {
            return SiteMatch.Coordinate;
        }

        height = spot.WorldY;
        return spot.WorldY is null ? SiteMatch.NoHeight : SiteMatch.Height;
    }

    /// <summary>读快照文件；文件不存在、根不是对象、缺 spots 都当作数据源错误报出来，不静默降级。</summary>
    public static MapSiteSnapshot Load(string path)
    {
        if (!File.Exists(path)) throw new MapSourceException("source-missing", path, "站点快照不存在");

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(Encoding.UTF8.GetString(File.ReadAllBytes(path)));
        }
        catch (JsonException ex)
        {
            throw new MapSourceException("bad-json", path, ex.Message);
        }

        return Parse(root, path);
    }

    /// <summary>从解析好的 JSON 建索引（冒烟直接喂字符串，不必落盘）。</summary>
    public static MapSiteSnapshot Parse(JsonNode? root, string origin)
    {
        if (root is not JsonObject document)
        {
            throw new MapSourceException("bad-json", origin, "根不是对象");
        }

        if (document["spots"] is not JsonObject spots)
        {
            throw new MapSourceException("bad-json", origin, "缺 spots（不是 apmap/3 快照）");
        }

        var index = new Dictionary<string, SiteSpot>(StringComparer.Ordinal);
        foreach (var (typeName, value) in spots)
        {
            if (value is not JsonObject table)
            {
                throw new MapSourceException("bad-json", origin, $"spots.{typeName} 不是对象");
            }

            AddTable(index, table, $"{origin}:spots.{typeName}");
        }

        return new MapSiteSnapshot(index);
    }

    private static void AddTable(Dictionary<string, SiteSpot> index, JsonObject table, string origin)
    {
        if (table["$col"] is not JsonArray names)
        {
            throw new MapSourceException("bad-json", origin, "缺 $col（列名表）");
        }

        if (table["c"] is not JsonArray columns)
        {
            throw new MapSourceException("bad-json", origin, "缺 c（列数据）");
        }

        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < names.Count; i++)
        {
            if (names[i] is JsonValue name && name.TryGetValue<string>(out var text)) positions[text] = i;
        }

        if (!positions.TryGetValue(SidColumn, out _)) return; // 没有 sid 列就没法关联，跳过整类

        var rows = 0;
        foreach (var column in columns)
        {
            if (column is JsonArray values) rows = Math.Max(rows, values.Count);
        }

        for (var row = 0; row < rows; row++)
        {
            var sid = Text(Cell(columns, positions, "sid", row));
            if (string.IsNullOrEmpty(sid)) continue;
            if (Number(Cell(columns, positions, "wx", row)) is not { } wx) continue;
            if (Number(Cell(columns, positions, "wz", row)) is not { } wz) continue;

            index[sid] = new SiteSpot(wx, Number(Cell(columns, positions, "wy", row)), wz);
        }
    }

    /// <summary>取一格：列名不存在、行超界、列不是数组，一律当 null。</summary>
    private static JsonNode? Cell(JsonArray columns, Dictionary<string, int> positions, string name, int row)
    {
        if (!positions.TryGetValue(name, out var index) || index >= columns.Count) return null;
        if (columns[index] is not JsonArray values || row >= values.Count) return null;
        return values[row];
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static double? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number) ? number : null;
}

/// <summary>快照里的一条点位：世界坐标 + 高度（wy 可能缺失）。</summary>
internal readonly record struct SiteSpot(double WorldX, double? WorldY, double WorldZ);

/// <summary>sid 关联的结果分类：转换器按它统计「带高度 / 坐标不一致 / 本来没高度」。</summary>
internal enum SiteMatch
{
    /// <summary>快照里没有这个 sid。</summary>
    None,

    /// <summary>sid 命中但 wx/wz 超出容差，不采纳（站点改版或错位）。</summary>
    Coordinate,

    /// <summary>命中并且有高度。</summary>
    Height,

    /// <summary>命中但这类点位本来就不带高度（如 mark、kiboHabitat）。</summary>
    NoHeight,
}
