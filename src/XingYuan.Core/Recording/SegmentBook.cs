using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using XingYuan.Core.Maps;
using XingYuan.Core.Navigation;

namespace XingYuan.Core.Recording;

/// <summary>
/// 2-4 分段台账里的一条记录：一条路线里「一段」的录制事实。
/// 同一 <see cref="RouteId"/> + <see cref="SegmentIndex"/> 只留最新一条，
/// <see cref="Version"/> 自增、<see cref="ReplacedCount"/> 记账，所以单段重录不会让段数变多。
/// </summary>
public sealed record RecordedSegment(
    string Id,
    string RouteId,
    int SegmentIndex,
    RouteSegment Segment,
    string RecordedAtUtc,
    string? Note)
{
    /// <summary>这段被录过几次：首次是 1，单段重录一次就是 2。</summary>
    public int Version { get; init; } = 1;

    /// <summary>被覆盖掉的旧版本数（首次是 0）。</summary>
    public int ReplacedCount { get; init; }
}

/// <summary>
/// 2-4 分段台账：以「路线 + 段序号」为键的单段录制记录。
///
/// 存在的理由：一条路线是若干段拼起来的，某一小段录歪了只该重录那一段，
/// 不该整条重来；但拼线时少一段也绝不能悄悄产出一条「看着完整、其实少一截」的路线，
/// 所以 <see cref="ToRoute"/> 对缺段一律报错。
///
/// 落盘是确定性 JSON：按 (routeId, segmentIndex) 排序、坐标三位小数、LF 换行、关掉中文转义，
/// 同一台账两次保存字节一致，评审可以直接 diff。
/// </summary>
public sealed class SegmentBook
{
    /// <summary>台账 schema 版本。加字段必须同时加校验与说明，不能悄悄改格式。</summary>
    public const int SchemaVersion = 1;

    /// <summary>与地图产物同一套精度：三位小数 = 1mm，同时把 double 噪声挡在盘外。</summary>
    public const int CoordinateDigits = 3;

    private readonly Dictionary<(string RouteId, int Index), RecordedSegment> _segments = new();

    /// <summary>台账里一共有多少条段记录（单段重录不增加这个数）。</summary>
    public int Count => _segments.Count;

    /// <summary>
    /// 写入一段。<paramref name="segment"/> 覆盖同 (RouteId, SegmentIndex) 的旧记录时
    /// Version 自增、ReplacedCount + 1；首次写入保持调用方给的版本号（缺省 1/0）。
    /// 录入即规整（三位小数 + 空串归一成 null），保证读回来的记录与内存里逐字段相等。
    /// </summary>
    public RecordedSegment Upsert(RecordedSegment segment)
    {
        ArgumentNullException.ThrowIfNull(segment);
        if (string.IsNullOrWhiteSpace(segment.RouteId))
        {
            throw new SegmentBookException("segment-bad:route-id", "routeId 不能为空");
        }

        if (segment.SegmentIndex < 0)
        {
            throw new SegmentBookException("segment-bad:segment-index", $"{segment.RouteId} 的段序号 {segment.SegmentIndex} 非法");
        }

        var normalized = Normalize(segment);
        var key = (normalized.RouteId, normalized.SegmentIndex);
        var stored = _segments.TryGetValue(key, out var existing)
            ? normalized with { Version = existing.Version + 1, ReplacedCount = existing.ReplacedCount + 1 }
            : normalized with { Version = Math.Max(1, normalized.Version), ReplacedCount = Math.Max(0, normalized.ReplacedCount) };

        _segments[key] = stored;
        return stored;
    }

    /// <summary>取某条路线的某一段；没有就返回 <c>null</c>（缺段由 <see cref="ToRoute"/> 负责报错）。</summary>
    public RecordedSegment? Get(string routeId, int segmentIndex) =>
        _segments.TryGetValue((routeId ?? string.Empty, segmentIndex), out var found) ? found : null;

    /// <summary>删掉某一段（重录错了想回到「没有这段」的状态时用）。返回是否真的删掉了一条。</summary>
    public bool Remove(string routeId, int segmentIndex) =>
        _segments.Remove((routeId ?? string.Empty, segmentIndex));

    /// <summary>某条路线的全部段，按段序号升序。</summary>
    public IReadOnlyList<RecordedSegment> List(string routeId) =>
        _segments.Values
            .Where(s => string.Equals(s.RouteId, routeId ?? string.Empty, StringComparison.Ordinal))
            .OrderBy(s => s.SegmentIndex)
            .ToArray();

    /// <summary>某条路线的段 id 顺序（喂给 <see cref="NextCyclic"/> 用的循环队列）。</summary>
    public IReadOnlyList<string> Order(string routeId) =>
        List(routeId).Select(s => s.Segment.Id).ToArray();

    /// <summary>
    /// 用已录制的段拼一条可执行路线。
    /// 段序号必须从 0 连续到 n-1：缺哪一段就报 <c>segment-missing:&lt;index&gt;</c>，
    /// 绝不产出一条悄悄少一段的路线（少一段的后果是执行器跑完第一段就「到达」，用户看到的是没跑完却说成功）。
    ///
    /// <paramref name="segmentCount"/> 是「这条路线本该有几段」的声明：
    /// 不传就按已录到的最大段序号推导 —— 那种推导只能发现中间的洞，发现不了**删掉末尾一段**
    /// （删掉最后一段后，最大序号跟着变小，推导结果正好等于剩下的段数，路线会安静地短一截）。
    /// 所以从界面/配置拼线时应当把段数一起传进来。
    /// </summary>
    public RouteDefinition ToRoute(string routeId, string name, string mapId, int loopCount = 1, int? segmentCount = null)
    {
        var recorded = List(routeId);
        var available = recorded.Count == 0 ? 0 : recorded[^1].SegmentIndex + 1;
        var expected = segmentCount ?? available;
        if (expected <= 0)
        {
            throw new SegmentBookException("segment-missing:0", $"路线 {routeId} 一段都没录，拒绝拼出空路线");
        }

        // 声明了段数却录多了：多出来的段会被悄悄丢掉，与"悄悄少一段"是同一个病，一样要报。
        if (available > expected)
        {
            throw new SegmentBookException("segment-count-mismatch:" + available.ToString(CultureInfo.InvariantCulture),
                $"路线 {routeId} 录了 {available} 段，声明的只有 {expected} 段：多出来的段会被悄悄丢掉");
        }

        var segments = new List<RouteSegment>(expected);
        for (var i = 0; i < expected; i++)
        {
            var found = Get(routeId, i)
                ?? throw new SegmentBookException("segment-missing:" + i.ToString(CultureInfo.InvariantCulture),
                    $"路线 {routeId} 缺第 {i} 段，拒绝拼出不完整的路线");
            segments.Add(found.Segment);
        }

        return new RouteDefinition(routeId ?? string.Empty, name ?? string.Empty, mapId ?? string.Empty,
            segments, null, Math.Max(1, loopCount));
    }

    /// <summary>
    /// 循环队列的最小实现：<paramref name="fromIndex"/> 是「上一次取到的下标」，-1 表示还没取过。
    /// 走到末尾回卷到 0；空队列明确报错而不是返回空串。
    /// </summary>
    public static (int Index, string Value) NextCyclic(IReadOnlyList<string> order, int fromIndex)
    {
        ArgumentNullException.ThrowIfNull(order);
        if (order.Count == 0)
        {
            throw new SegmentBookException("segment-order-empty", "循环队列为空，取不到下一段");
        }

        var next = fromIndex < 0 ? 0 : (fromIndex + 1) % order.Count;
        return (next, order[next]);
    }

    /// <summary>确定性文本：键顺序固定、按 (routeId, segmentIndex) 排序、LF 换行、结尾一个换行。</summary>
    public string ToJsonText()
    {
        var segments = new JsonArray();
        foreach (var s in _segments.Values
                     .OrderBy(s => s.RouteId, StringComparer.Ordinal)
                     .ThenBy(s => s.SegmentIndex))
        {
            var node = new JsonObject
            {
                ["id"] = s.Id,
                ["routeId"] = s.RouteId,
                ["segmentIndex"] = s.SegmentIndex,
                ["version"] = s.Version,
                ["replacedCount"] = s.ReplacedCount,
                ["recordedAtUtc"] = s.RecordedAtUtc,
                ["segment"] = SegmentNode(s.Segment),
            };
            if (!string.IsNullOrEmpty(s.Note)) node["note"] = s.Note;
            segments.Add(node);
        }

        var root = new JsonObject
        {
            ["schema"] = SchemaVersion,
            ["segments"] = segments,
        };

        // 中文备注按原样写出（默认编码器会转成 \uXXXX）：台账是给人 review 的。
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        var text = root.ToJsonString(options);
        return text.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    public byte[] ToJsonBytes() => Encoding.UTF8.GetBytes(ToJsonText());

    /// <summary>写盘（每次都是整份重写：台账很小，增量写反而多一类坏文件）。</summary>
    public void Save(string path)
    {
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        File.WriteAllText(full, ToJsonText(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    /// <summary>读盘。文件不存在或内容坏掉都报 <c>segment-book-bad:&lt;detail&gt;</c>，不返回半份台账。</summary>
    public static SegmentBook Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw BadFile("path", "路径为空");
        if (!File.Exists(path)) throw BadFile("missing", path);
        return Parse(File.ReadAllText(path), path);
    }

    /// <summary>从 JSON 文本读台账，<paramref name="origin"/> 只用于错误定位。</summary>
    public static SegmentBook Parse(string json, string origin = "segment-book")
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw BadFile("bad-json", $"{origin}: {ex.Message}");
        }

        if (root is not JsonObject obj) throw BadFile("bad-json", $"{origin}: 根不是对象");

        var schema = ReadInt(obj, "schema", origin);
        if (schema != SchemaVersion)
        {
            throw BadFile("schema-unsupported", $"{origin}: schema={schema.ToString(CultureInfo.InvariantCulture)}，本程序只认 {SchemaVersion}");
        }

        var book = new SegmentBook();
        foreach (var item in ReadArray(obj, "segments", origin))
        {
            if (item is not JsonObject node) throw BadFile("bad-json", $"{origin}: segments 里有非对象");
            var recorded = new RecordedSegment(
                ReadStringOrEmpty(node, "id", origin),
                ReadString(node, "routeId", origin),
                ReadInt(node, "segmentIndex", origin),
                ReadSegment(node["segment"] as JsonObject ?? throw BadFile("bad-json", $"{origin}: 缺 segment 对象"), origin),
                ReadStringOrEmpty(node, "recordedAtUtc", origin),
                ReadOptionalString(node, "note"))
            {
                Version = ReadInt(node, "version", origin),
                ReplacedCount = ReadInt(node, "replacedCount", origin),
            };

            // 直接用 Upsert 会自增版本号，这里要的是「读回原样」。
            var key = (recorded.RouteId, recorded.SegmentIndex);
            if (book._segments.ContainsKey(key))
            {
                throw BadFile("duplicate-segment",
                    $"{origin}: {recorded.RouteId}#{recorded.SegmentIndex.ToString(CultureInfo.InvariantCulture)} 重复");
            }

            book._segments[key] = recorded;
        }

        return book;
    }

    private static RecordedSegment Normalize(RecordedSegment segment) => segment with
    {
        Id = segment.Id ?? string.Empty,
        RouteId = segment.RouteId,
        Segment = NormalizeSegment(segment.Segment),
        RecordedAtUtc = segment.RecordedAtUtc ?? string.Empty,
        Note = string.IsNullOrEmpty(segment.Note) ? null : segment.Note,
    };

    private static RouteSegment NormalizeSegment(RouteSegment segment) => segment with
    {
        Id = segment.Id ?? string.Empty,
        Name = segment.Name ?? string.Empty,
        StartAnchor = string.IsNullOrEmpty(segment.StartAnchor) ? null : segment.StartAnchor,
        Points = segment.Points
            .Select(p => p with
            {
                Id = p.Id ?? string.Empty,
                X = MapPackage.Round(p.X),
                Z = MapPackage.Round(p.Z),
                ArriveRadius = MapPackage.Round(p.ArriveRadius),
            })
            .ToArray(),
    };

    private static JsonObject SegmentNode(RouteSegment segment)
    {
        var points = new JsonArray();
        foreach (var p in segment.Points)
        {
            points.Add(new JsonObject
            {
                ["id"] = p.Id,
                ["x"] = p.X,
                ["z"] = p.Z,
                ["kind"] = PointKindName(p.Kind),
                ["markerId"] = p.MarkerId,
                ["arriveRadius"] = p.ArriveRadius,
            });
        }

        var node = new JsonObject
        {
            ["id"] = segment.Id,
            ["name"] = segment.Name,
            ["flying"] = segment.Flying,
            ["mounted"] = segment.Mounted,
            ["points"] = points,
        };
        if (!string.IsNullOrEmpty(segment.StartAnchor)) node["startAnchor"] = segment.StartAnchor;
        return node;
    }

    private static RouteSegment ReadSegment(JsonObject node, string origin)
    {
        var points = new List<RoutePoint>();
        foreach (var item in ReadArray(node, "points", origin))
        {
            if (item is not JsonObject point) throw BadFile("bad-json", $"{origin}: points 里有非对象");
            var kindName = ReadString(point, "kind", origin);
            if (!TryParsePointKind(kindName, out var kind))
            {
                throw BadFile("unknown-kind", $"{origin}: 点位 {ReadStringOrEmpty(point, "id", origin)} 的 kind={kindName}");
            }

            points.Add(new RoutePoint(
                ReadStringOrEmpty(point, "id", origin),
                ReadDouble(point, "x", origin),
                ReadDouble(point, "z", origin),
                kind,
                ReadInt(point, "markerId", origin),
                ReadDouble(point, "arriveRadius", origin)));
        }

        return new RouteSegment(
            ReadStringOrEmpty(node, "id", origin),
            ReadStringOrEmpty(node, "name", origin),
            points,
            ReadBool(node, "flying", origin),
            ReadBool(node, "mounted", origin),
            ReadOptionalString(node, "startAnchor"));
    }

    private static string PointKindName(RoutePointKind kind) => kind switch
    {
        RoutePointKind.Waypoint => "waypoint",
        RoutePointKind.Action => "action",
        RoutePointKind.Starvein => "starvein",
        RoutePointKind.Landing => "landing",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static bool TryParsePointKind(string? text, out RoutePointKind kind)
    {
        switch (text)
        {
            case "waypoint": kind = RoutePointKind.Waypoint; return true;
            case "action": kind = RoutePointKind.Action; return true;
            case "starvein": kind = RoutePointKind.Starvein; return true;
            case "landing": kind = RoutePointKind.Landing; return true;
            default: kind = default; return false;
        }
    }

    private static JsonArray ReadArray(JsonObject obj, string property, string origin) =>
        obj[property] as JsonArray ?? throw BadFile("bad-json", $"{origin}: 缺数组 {property}");

    private static string ReadString(JsonObject obj, string property, string origin) =>
        obj[property]?.GetValue<string>() is { Length: > 0 } text
            ? text
            : throw BadFile("bad-json", $"{origin}: 缺字符串 {property}");

    /// <summary>
    /// 允许空串的字符串字段。id / name / recordedAtUtc 都可能是空串（录入侧规整成 "" 而不是 null），
    /// 用 <see cref="ReadString"/> 读它们会让「存得下、读不回」——存盘成功、重启却报坏文件。
    /// </summary>
    private static string ReadStringOrEmpty(JsonObject obj, string property, string origin) =>
        obj[property] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : throw BadFile("bad-json", $"{origin}: 缺字符串 {property}");

    private static string? ReadOptionalString(JsonObject obj, string property) =>
        obj[property] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static int ReadInt(JsonObject obj, string property, string origin) =>
        obj[property] is JsonValue value && value.TryGetValue<int>(out var number)
            ? number
            : throw BadFile("bad-json", $"{origin}: 缺整数 {property}");

    private static double ReadDouble(JsonObject obj, string property, string origin) =>
        obj[property] is JsonValue value && value.TryGetValue<double>(out var number)
            ? number
            : throw BadFile("bad-json", $"{origin}: 缺数字 {property}");

    private static bool ReadBool(JsonObject obj, string property, string origin) =>
        obj[property] is JsonValue value && value.TryGetValue<bool>(out var flag)
            ? flag
            : throw BadFile("bad-json", $"{origin}: 缺布尔 {property}");

    private static SegmentBookException BadFile(string detail, string origin) =>
        new("segment-book-bad:" + detail, origin);
}

/// <summary>
/// 分段台账的失败说法。<see cref="Code"/> 是给用户与断言看的稳定字符串
/// （<c>segment-missing:1</c> / <c>segment-book-bad:bad-json</c>），不要把 .NET 异常消息当判据。
/// </summary>
public sealed class SegmentBookException(string code, string detail) : Exception($"{code}: {detail}")
{
    public string Code { get; } = code;

    public string Detail { get; } = detail;
}
