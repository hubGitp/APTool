using System.Globalization;
using System.Text;
using System.Text.Json;

namespace XingYuan.Core.Gacha;

// 计划 3-4「2A 解析与去重」：自有抽卡数据的两个首版口径。
//
// JSON v1（schema 固定 xingyuan.gacha/1）：
//   {"schema":"xingyuan.gacha/1","items":[{"id":"123","pool":"standard","item":"星尘","rarity":3,"at":"2026-12-11T08:00:00+08:00"}]}
//   顶层也接受直接给数组（等价于只有 items 的匿名批次，此时不做 schema 校验）。
//   id 可缺、可为数字或数字字符串；缺 items / schema 不是 v1 / 语法错 / 深度超限各有具名原因。
//
// CSV v1：表头 id,pool,item,rarity,at（大小写不敏感、列顺序随意、id 列可缺），
//   RFC 4180（"" 转义、引号内可含逗号与换行），行尾 CRLF/LF 都认，整份文件允许带 BOM。
//
// 共同口径：
//   · 字节数按 UTF-8 计（不是字符串长度，一个汉字三字节），超过 GachaLimits.MaxTextBytes
//     整体 parse-too-large；空文本/全空白 parse-empty；行数超 GachaLimits.MaxRows
//     整体 parse-too-many-rows。
//   · 时间必须自带偏移（Z 或 ±hh:mm）：缺偏移一律 timezone-missing，绝不按本机时区猜；
//     有偏移就归一到 UTC 存 OccurredAt，原始偏移与精度另存。
//   · 带秒 → 秒精度，只到分 → 分钟精度；同一秒内多条完全合法，不去重也不报错。
//   · 所有失败都是具名原因字符串：解析入口不抛裸异常（只有内存耗尽这类不可恢复的情况例外）。

/// <summary>单条解析结论。</summary>
/// <param name="Record">
/// 解析出的记录。稀有度非法时记录仍带出来（<see cref="GachaRecord.Rarity"/> 记
/// <see cref="GachaRarity.Unknown"/>），好让预览显示原始行；字段缺失、缺时区或坏时间时一律
/// <c>null</c>——拿一条时间不可信的记录入库，比没有这条记录更糟。
/// </param>
/// <param name="Reason">具名原因；<c>null</c> 表示这条可用。</param>
public sealed record GachaParseItem(GachaRecord? Record, string? Reason);

/// <summary>一次解析的整体结论。</summary>
/// <param name="Items">逐条结论；整体失败时为空。</param>
public sealed record GachaParseResult(IReadOnlyList<GachaParseItem> Items)
{
    /// <summary>整体失败原因（<c>parse-empty</c> / <c>parse-too-large</c> / …）；<c>null</c> 表示整体成功。</summary>
    public string? FatalReason { get; private init; }

    /// <summary>可用条数（<see cref="GachaParseItem.Reason"/> 为 <c>null</c>）。</summary>
    public int Accepted => Items.Count(static item => item.Reason is null);

    /// <summary>被拒条数（含只坏稀有度、记录仍带出来的行）。</summary>
    public int Rejected => Items.Count(static item => item.Reason is not null);

    /// <summary>整体是否成功。注意：整体成功不等于每条都可用，逐条原因看 <see cref="Items"/>。</summary>
    public bool Ok => FatalReason is null;

    /// <summary>整体失败：只带一个具名原因，<see cref="Items"/> 为空。</summary>
    internal static GachaParseResult Failure(string reason) => new GachaParseResult([]) { FatalReason = reason };
}

/// <summary>自有抽卡数据解析器：JSON v1 / CSV v1 / 按首字符自动判形。</summary>
public static class GachaParser
{
    private const string SchemaV1 = "xingyuan.gacha/1";

    /// <summary>判形时要跳过的字符：BOM 与空白。</summary>
    private static readonly char[] ProbeTrim = ['\uFEFF', ' ', '\t', '\r', '\n', '\f', '\v'];

    /// <summary>CSV 必需列，顺序即检查顺序（原因里用的也是这套规范小写列名）。</summary>
    private static readonly string[] RequiredColumns = ["pool", "item", "rarity", "at"];

    /// <summary>解析 JSON v1。<paramref name="regionId"/> 由调用方确认为哪个服区，解析器只负责写进记录。</summary>
    public static GachaParseResult ParseJson(string text, string regionId, string sourceNamespace = "json-v1")
    {
        if (Gate(text, out var body) is { } fatal) return fatal;
        return ParseJsonBody(body, regionId, sourceNamespace);
    }

    /// <summary>解析 UTF-8 CSV v1（RFC 4180，允许 BOM）。</summary>
    public static GachaParseResult ParseCsv(string text, string regionId, string sourceNamespace = "csv-v1")
    {
        if (Gate(text, out var body) is { } fatal) return fatal;
        return ParseCsvBody(body, regionId, sourceNamespace);
    }

    /// <summary>跳过 BOM 与空白后看首字符：<c>{</c>/<c>[</c> 按 JSON，其余按 CSV。</summary>
    public static GachaParseResult ParseAuto(string text, string regionId)
    {
        // 判形不做限额判断：限额、空文本、BOM 都只在具体解析器里判一次，口径只留一份。
        var input = text ?? string.Empty;
        var probe = input.TrimStart(ProbeTrim);
        return probe.Length > 0 && probe[0] is '{' or '[' ? ParseJson(input, regionId) : ParseCsv(input, regionId);
    }

    /// <summary>两种口径共用的入口门禁：空文本、字节上限，并去掉前导 BOM。</summary>
    private static GachaParseResult? Gate(string? text, out string body)
    {
        body = string.Empty;
        if (text is null) return GachaParseResult.Failure("parse-empty");
        // 按 UTF-8 字节数卡上限：字符串长度不等于字节数，用 Length 会让三字节字符放过三倍。
        if (Encoding.UTF8.GetByteCount(text) > GachaLimits.MaxTextBytes) return GachaParseResult.Failure("parse-too-large");
        var stripped = StripBom(text);
        if (string.IsNullOrWhiteSpace(stripped)) return GachaParseResult.Failure("parse-empty");
        body = stripped;
        return null;
    }

    private static string StripBom(string text) => text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;

    private static GachaParseResult ParseJsonBody(string body, string regionId, string sourceNamespace)
    {
        // 深度先自查：JsonDocument 遇到深层嵌套也抛 JsonException，与语法错混在同一个异常里分不出来，
        // 而这两种失败对用户的意义完全不同（前者是文件太怪，后者是文件坏了）。
        if (ExceedsDepth(body, GachaLimits.MaxJsonDepth)) return GachaParseResult.Failure("parse-json-depth");

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body, new JsonDocumentOptions
            {
                MaxDepth = GachaLimits.MaxJsonDepth,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
            });
        }
        catch (JsonException)
        {
            // 语法错（含重复键之外的写法问题）统一按 parse-json-invalid 回报；深度已在上一步判过。
            return GachaParseResult.Failure("parse-json-invalid");
        }

        using (document)
        {
            var root = document.RootElement;
            JsonElement items;
            if (root.ValueKind == JsonValueKind.Array)
            {
                items = root;
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (!root.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.String)
                {
                    return GachaParseResult.Failure("parse-missing-field:schema");
                }

                if (!string.Equals(schema.GetString(), SchemaV1, StringComparison.Ordinal))
                {
                    return GachaParseResult.Failure("parse-unsupported-version");
                }

                if (!root.TryGetProperty("items", out items) || items.ValueKind != JsonValueKind.Array)
                {
                    return GachaParseResult.Failure("parse-missing-field:items");
                }
            }
            else
            {
                // 顶层既不是对象也不是数组：这份文件不可能按 v1 读，按缺 schema 处理。
                return GachaParseResult.Failure("parse-missing-field:schema");
            }

            if (items.GetArrayLength() > GachaLimits.MaxRows) return GachaParseResult.Failure("parse-too-many-rows");

            var parsed = new List<GachaParseItem>(items.GetArrayLength());
            foreach (var element in items.EnumerateArray()) parsed.Add(ParseJsonItem(element, regionId, sourceNamespace));
            return new GachaParseResult(parsed);
        }
    }

    private static GachaParseItem ParseJsonItem(JsonElement element, string regionId, string sourceNamespace)
    {
        // 数组里混进标量：没有字段可读，按缺 item 字段拒绝（原因里仍能让人定位到那一行）。
        if (element.ValueKind != JsonValueKind.Object) return new GachaParseItem(null, "parse-missing-field:item");

        return BuildItem(
            ReadId(element),
            ReadText(element, "pool"),
            ReadText(element, "item"),
            ReadRarity(element),
            ReadText(element, "at"),
            regionId,
            sourceNamespace,
            "json");
    }

    /// <summary>取字符串字段并去首尾空白；缺、空、非字符串一律 <c>null</c>（交给字段必填判定）。</summary>
    private static string? ReadText(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String) return null;
        var value = property.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>稀有度原值：数字取整数文本，字符串原样交出，其余（对象/数组/布尔/null）按缺失处理。</summary>
    private static string? ReadRarity(JsonElement element)
    {
        if (!element.TryGetProperty("rarity", out var property)) return null;
        return property.ValueKind switch
        {
            JsonValueKind.Number => property.TryGetInt32(out var number) ? number.ToString(CultureInfo.InvariantCulture) : property.GetRawText(),
            JsonValueKind.String => property.GetString(),
            _ => null,
        };
    }

    private static long? ReadId(JsonElement element)
    {
        if (!element.TryGetProperty("id", out var property)) return null;
        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out var number)) return number;
        if (property.ValueKind == JsonValueKind.String
            && long.TryParse(property.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        // 编号不可解析：按「来源没编号」处理，去重阶段判 identity-ambiguous，比硬编一个假编号安全。
        return null;
    }

    private static GachaParseResult ParseCsvBody(string body, string regionId, string sourceNamespace)
    {
        // 表头 + MaxRows 数据行 + 1 条余量：拆到余量就能确定「行数超限」，剩下的不必再拆（省内存）。
        var rows = SplitCsv(body, GachaLimits.MaxRows + 2);
        if (rows.Count <= 1) return GachaParseResult.Failure("parse-empty");
        if (rows.Count > GachaLimits.MaxRows + 1) return GachaParseResult.Failure("parse-too-many-rows");

        var header = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < rows[0].Count; i++)
        {
            var name = rows[0][i].Trim();
            // 同名列表头只认第一列：重复列是导出工具的毛病，不该让后面的值悄悄覆盖前面的。
            if (name.Length > 0) header.TryAdd(name, i);
        }

        foreach (var required in RequiredColumns)
        {
            if (!header.ContainsKey(required)) return GachaParseResult.Failure("parse-missing-field:" + required);
        }

        var idColumn = header.TryGetValue("id", out var idIndex) ? idIndex : -1;
        var poolColumn = header["pool"];
        var itemColumn = header["item"];
        var rarityColumn = header["rarity"];
        var atColumn = header["at"];

        var parsed = new List<GachaParseItem>(rows.Count - 1);
        for (var i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            // 空行（含文件末尾多出来的那一个换行）不是数据行：不算行数，也不报 parse-* 原因。
            if (IsBlankRow(row)) continue;

            parsed.Add(BuildItem(
                ReadCsvId(Cell(row, idColumn)),
                Cell(row, poolColumn),
                Cell(row, itemColumn),
                Cell(row, rarityColumn),
                Cell(row, atColumn),
                regionId,
                sourceNamespace,
                "csv"));
        }

        return new GachaParseResult(parsed);
    }

    /// <summary>取单元格并去首尾空白；越界（该行字段比表头少）或空值返回 <c>null</c>。</summary>
    private static string? Cell(List<string> row, int index)
    {
        if (index < 0 || index >= row.Count) return null;
        var value = row[index].Trim();
        return value.Length == 0 ? null : value;
    }

    private static long? ReadCsvId(string? text)
        => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private static bool IsBlankRow(List<string> row) => row.TrueForAll(static cell => cell.Trim().Length == 0);

    /// <summary>
    /// RFC 4180 拆分：<c>""</c> 转义、引号内可含逗号与换行、CRLF 与 LF 都是行尾。
    /// 产出够 <paramref name="maxRecords"/> 条记录就停手——调用方只需要知道「超限了」，
    /// 没必要为一份怪文件把剩下的几百万行全拆成字符串。引号出现在字段中间按字面处理，
    /// 未闭合的引号一直吃到文件末尾（不另造一个原因：能救的数据尽量救出来，坏字段归到那条的具名原因上）。
    /// </summary>
    private static List<List<string>> SplitCsv(string body, int maxRecords)
    {
        var rows = new List<List<string>>();
        var cells = new List<string>();
        var cell = new StringBuilder();
        var inQuotes = false;
        var i = 0;
        while (i < body.Length)
        {
            var c = body[i];
            if (inQuotes)
            {
                if (c != '"')
                {
                    cell.Append(c);
                    i++;
                    continue;
                }

                if (i + 1 < body.Length && body[i + 1] == '"')
                {
                    cell.Append('"');
                    i += 2;
                    continue;
                }

                inQuotes = false;
                i++;
                continue;
            }

            switch (c)
            {
                case '"':
                    if (cell.Length == 0) inQuotes = true;
                    else cell.Append('"');
                    i++;
                    continue;
                case ',':
                    cells.Add(cell.ToString());
                    cell.Clear();
                    i++;
                    continue;
                case '\r':
                    i += i + 1 < body.Length && body[i + 1] == '\n' ? 2 : 1;
                    cells.Add(cell.ToString());
                    cell.Clear();
                    rows.Add(cells);
                    cells = [];
                    if (rows.Count >= maxRecords) return rows;
                    continue;
                case '\n':
                    i++;
                    cells.Add(cell.ToString());
                    cell.Clear();
                    rows.Add(cells);
                    cells = [];
                    if (rows.Count >= maxRecords) return rows;
                    continue;
                default:
                    cell.Append(c);
                    i++;
                    continue;
            }
        }

        // 文件末尾没有换行：最后一格也要收进来。刚好以换行结束的话这里什么都不剩。
        if (cells.Count > 0 || cell.Length > 0)
        {
            cells.Add(cell.ToString());
            rows.Add(cells);
        }

        return rows;
    }

    /// <summary>
    /// 两种口径共用的记录装配，判定顺序：必填字段 → 时间（缺偏移 / 坏时间）→ 稀有度。
    /// 只有稀有度非法时仍带出记录（<see cref="GachaRarity.Unknown"/>），其余拒绝一律 <c>Record = null</c>。
    /// </summary>
    private static GachaParseItem BuildItem(
        long? sourceId,
        string? pool,
        string? item,
        string? rarityRaw,
        string? atRaw,
        string regionId,
        string sourceNamespace,
        string sourceFormat)
    {
        if (pool is null) return new GachaParseItem(null, "parse-missing-field:pool");
        if (item is null) return new GachaParseItem(null, "parse-missing-field:item");
        if (atRaw is null) return new GachaParseItem(null, "parse-missing-field:at");

        var time = ResolveTime(atRaw);
        if (time.Reason is not null) return new GachaParseItem(null, time.Reason);

        var rarity = ResolveRarity(rarityRaw);
        var record = new GachaRecord(
            sourceId,
            regionId,
            pool,
            item,
            rarity.Rarity,
            time.Utc,
            time.OffsetMinutes,
            time.Precision,
            sourceNamespace,
            sourceFormat);
        return new GachaParseItem(record, rarity.Reason);
    }

    private static (DateTimeOffset Utc, int OffsetMinutes, GachaTimePrecision Precision, string? Reason) ResolveTime(string raw)
    {
        var text = raw.Trim();
        // 缺偏移不猜：猜出来的时间是错的，而错误的时间会污染「抽取间隔」这种按时间算的统计。
        if (!HasUtcOffset(text)) return (default, 0, GachaTimePrecision.Minute, "timezone-missing");
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return (default, 0, GachaTimePrecision.Minute, "parse-bad-time");
        }

        return (parsed.ToUniversalTime(), (int)parsed.Offset.TotalMinutes, PrecisionOf(text), null);
    }

    /// <summary>时间串的精度：本地时间部分有两处冒号（hh:mm:ss）→ 秒级，只有一处 → 分钟级。</summary>
    private static GachaTimePrecision PrecisionOf(string text)
    {
        var end = text[^1] is 'Z' or 'z' ? text.Length - 1 : text.Length - 6;
        var colons = 0;
        for (var i = 0; i < end && i < text.Length; i++)
        {
            if (text[i] == ':') colons++;
        }

        return colons >= 2 ? GachaTimePrecision.Second : GachaTimePrecision.Minute;
    }

    /// <summary>末尾是否带 UTC 偏移：<c>Z</c> 或 <c>±hh:mm</c>。日期里的减号不算偏移。</summary>
    private static bool HasUtcOffset(string text)
    {
        if (text.Length == 0) return false;
        if (text[^1] is 'Z' or 'z') return true;
        if (text.Length < 6) return false;
        return text[^6] is '+' or '-' && IsDigits(text, text.Length - 5, 2) && text[^3] == ':' && IsDigits(text, text.Length - 2, 2);
    }

    private static bool IsDigits(string text, int start, int count)
    {
        for (var i = start; i < start + count; i++)
        {
            if (!char.IsAsciiDigit(text[i])) return false;
        }

        return true;
    }

    private static (GachaRarity Rarity, string? Reason) ResolveRarity(string? raw)
    {
        if (raw is null) return (GachaRarity.Unknown, "parse-missing-field:rarity");
        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            return (GachaRarity.Unknown, "parse-bad-rarity");
        }

        return value switch
        {
            3 => (GachaRarity.R, null),
            4 => (GachaRarity.SR, null),
            5 => (GachaRarity.SSR, null),
            _ => (GachaRarity.Unknown, "parse-bad-rarity"),
        };
    }

    /// <summary>
    /// JSON 文本的括号嵌套是否超过 <paramref name="maxDepth"/>。字符串里的括号不算，
    /// 转义只认 <c>\\</c>（JSON 里引号一定被转义，所以只需要这一层判断）。
    /// </summary>
    private static bool ExceedsDepth(string text, int maxDepth)
    {
        var depth = 0;
        var inString = false;
        var escaped = false;
        foreach (var c in text)
        {
            if (inString)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }

            switch (c)
            {
                case '"':
                    inString = true;
                    break;
                case '{' or '[':
                    depth++;
                    if (depth > maxDepth) return true;
                    break;
                case '}' or ']':
                    // 括号不配对交给 JsonDocument 去报语法错，这里只负责深度。
                    if (depth > 0) depth--;
                    break;
                default:
                    break;
            }
        }

        return false;
    }
}
