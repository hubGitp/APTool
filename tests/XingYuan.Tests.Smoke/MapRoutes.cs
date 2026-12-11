using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XingYuan.Core.Maps;

/// <summary>
/// 内置路线转换：参考产品的 routes.json 里每条路线按图分「segs」，还捎带绘制细节
/// （lines / vias / dashed / region）。本地地图页按点位顺序自己连线，所以只留路线描述
/// 与每图的点位集合、星脉节点、路段顺序；源里的点位 id 是整数，统一转成本地展示层的字符串 id。
/// </summary>
internal static class MapRoutes
{
    /// <summary>产物文件名，与 display/ 同级放在导入根下。</summary>
    public const string FileName = "routes.json";

    private const string SourceFileName = "routes.json";

    /// <summary>把外部 routes.json 压成内置路线清单；源里没有这个文件就当没有内置路线（不算错）。</summary>
    public static MapRoutesResult Run(
        string sourceRoot, string outputRoot, string displayRoot, IReadOnlyList<string> ids)
    {
        var target = Path.Combine(outputRoot, FileName);
        var sourcePath = Path.Combine(sourceRoot, SourceFileName);
        if (!File.Exists(sourcePath))
        {
            return new MapRoutesResult(target, 0, 0);
        }

        if (JsonNode.Parse(File.ReadAllText(sourcePath)) is not JsonArray array)
        {
            throw new MapSourceException("bad-json", SourceFileName, "根不是数组");
        }

        var routes = new JsonArray();
        var segCount = 0;
        foreach (var node in array)
        {
            if (node is not JsonObject route) continue;
            if (Text(route, "key") is not { Length: > 0 } key || Text(route, "name") is not { Length: > 0 } name) continue;

            var maps = new JsonObject();
            foreach (var id in ids)
            {
                // 只认本地产出的展示层：源里过期的点位、没转的图都不进包，界面点不到就不该列
                var displayIds = DisplayMarkerIds(Path.Combine(displayRoot, id + ".json"));
                if (displayIds.Count == 0) continue;
                var map = ReadMap(route, id, displayIds);
                if (map is null) continue;
                maps[id] = map;
                segCount += (map["segs"] as JsonArray)?.Count ?? 0;
            }

            if (maps.Count == 0) continue;
            var entry = new JsonObject
            {
                ["key"] = key,
                ["name"] = name,
                ["maps"] = maps,
            };
            Put(entry, "color", Text(route, "color"));
            Put(entry, "icon", Text(route, "icon"));
            Put(entry, "desc", Text(route, "desc"));
            routes.Add(entry);
        }

        var root = new JsonObject { ["schema"] = 1, ["routes"] = routes };
        Directory.CreateDirectory(outputRoot);
        File.WriteAllText(
            target,
            root.ToJsonString(new JsonSerializerOptions { WriteIndented = false }),
            new UTF8Encoding(false));
        return new MapRoutesResult(target, routes.Count, segCount);
    }

    /// <summary>
    /// 单张图的路线数据：点位集合、路段顺序、星脉节点；全部按本地存在的点位 id 过滤。
    /// 源里的 <c>start</c> 值域 0..31，既不是 order 序号也不是点位 id，语义不明就不搬（本地按 order 排）。
    /// </summary>
    private static JsonObject? ReadMap(JsonObject route, string id, HashSet<string> displayIds)
    {
        var segs = new JsonArray();
        foreach (var seg in Items(route, "segs", id))
        {
            var order = Ids(seg["order"] as JsonArray, displayIds);
            if (order.Count == 0) continue;
            var item = new JsonObject
            {
                ["name"] = Text(seg, "name") ?? string.Empty,
                ["order"] = order,
            };
            Put(item, "color", Text(seg, "color"));
            segs.Add(item);
        }

        var markers = Ids(Flatten(route, "markers", id), displayIds);
        var starvein = Ids(Flatten(route, "starvein", id), displayIds);
        if (markers.Count == 0 && segs.Count == 0) return null;

        var map = new JsonObject();
        if (markers.Count > 0) map["markers"] = markers;
        if (segs.Count > 0) map["segs"] = segs;
        if (starvein.Count > 0) map["starvein"] = starvein;
        return map;
    }

    /// <summary>
    /// 源里 markers / starvein 有两代写法：新版直接把点位 id 列成数组，旧版包成「[{markerIds:[…]}]」分段结构；
    /// 两种都摊平成 id 流，别让格式差异把整批点位吞掉。
    /// </summary>
    private static IEnumerable<JsonNode?> Flatten(JsonObject route, string key, string id)
    {
        if (route[key]?[id] is not JsonArray items)
        {
            yield break;
        }

        foreach (var item in items)
        {
            if (item is JsonObject obj && obj["markerIds"] is JsonArray nested)
            {
                foreach (var node in nested)
                {
                    yield return node;
                }

                continue;
            }

            yield return item;
        }
    }

    private static IEnumerable<JsonObject> Items(JsonObject route, string key, string id) =>
        route[key]?[id] is JsonArray array ? array.OfType<JsonObject>() : [];

    /// <summary>id 列表去重保序；给了 allowed 就只留本地存在的那些。</summary>
    private static JsonArray Ids(IEnumerable<JsonNode?>? nodes, HashSet<string>? allowed)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new JsonArray();
        if (nodes is null) return result;
        foreach (var node in nodes)
        {
            if (IdOf(node) is not { Length: > 0 } id) continue;
            if (allowed is not null && !allowed.Contains(id)) continue;
            if (seen.Add(id)) result.Add(id);
        }

        return result;
    }

    /// <summary>读本地展示层这条图的点位 id：源里的整数 id 与展示层字符串 id 是同一套编号。</summary>
    private static HashSet<string> DisplayMarkerIds(string path)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (!File.Exists(path)) return ids;
        if (JsonNode.Parse(File.ReadAllText(path))?["markers"] is not JsonArray markers) return ids;
        foreach (var marker in markers.OfType<JsonObject>())
        {
            if (Text(marker, "id") is { Length: > 0 } id) ids.Add(id);
        }

        return ids;
    }

    /// <summary>源里点位 id 是整数，本地展示层是字符串。</summary>
    private static string? IdOf(JsonNode? node) => node switch
    {
        null => null,
        JsonValue value when value.TryGetValue<int>(out var number) => number.ToString(CultureInfo.InvariantCulture),
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        _ => null,
    };

    private static string? Text(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static void Put(JsonObject target, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value)) target[key] = value;
    }
}

/// <summary>内置路线产物：文件路径、路线条数、路段总数。</summary>
internal sealed record MapRoutesResult(string Path, int Routes, int Segs)
{
    public string Summary => Routes == 0
        ? string.Create(CultureInfo.InvariantCulture, $"内置路线：源里没有 {MapRoutes.FileName}，跳过（{Path}）")
        : string.Create(CultureInfo.InvariantCulture, $"内置路线 {Routes} 条 / 路段 {Segs} 段 → {Path}");
}
