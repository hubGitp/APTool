using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace MapApp;

/// <summary>素素串解出来的一条路线（中间结果）。</summary>
public sealed class SusuDecoded
{
    public string Name = "";
    public string Icon = "";
    public string Desc = "";
    public string Map = "";
    public string Mode = "";
    public List<SusuDecodedSegment> Segments = new();
}

public sealed class SusuDecodedSegment
{
    public string Color = "#7fb8ff";
    public string Name = "";
    public List<string> Sids = new();
}

public sealed class SusuDecodeResult
{
    public List<CustomRoute> Routes { get; } = new();
    /// <summary>可以给用户看的中文提示（不支持的地图、无可用点位等）。</summary>
    public List<string> Warnings { get; } = new();
    /// <summary>本地没有的点位数量（按 sid 查不到）。</summary>
    public int Skipped { get; set; }
    /// <summary>整条串都解析不了：界面只提示一句话。</summary>
    public bool Unsupported { get; set; }
}

/// <summary>
/// 素素地图路线串（纯文本、长度前缀、点位用 sid 引用）的编解码。
/// 格式说明见 docs/素素串格式规范.md（唯一源）。
/// 这里只做「串 ⇄ 路线」的转换，落到本地点位、做校验由调用方负责。
/// </summary>
public static class SusuCodec
{
    /// <summary>路段颜色调色板（下标即串里的颜色码，base36）。</summary>
    public static readonly string[] Palette =
    {
        "#7fb8ff", "#4f5fd6", "#b28cff", "#b548c4", "#ff8fb4", "#d13c46", "#ff9a5c",
        "#b8871a", "#ffd95c", "#9cb52c", "#7fd98a", "#2c9478", "#6fd8e8", "#268ba0",
    };

    /// <summary>分类短代码 ⇄ 站点分类英文名（本项目数据实测，16 个分类全覆盖）。</summary>
    private static readonly (string Code, string Family)[] Families =
    {
        ("b", "boss"), ("c", "chest"), ("co", "collection"), ("dc", "dailyChest"),
        ("en", "eggNest"), ("ec", "exploreChallenge"), ("g", "gather"), ("kd", "kiboDuel"),
        ("kh", "kiboHabitat"), ("kp", "kiboPuzzle"), ("m", "mark"), ("o", "oculus"),
        ("r", "reading"), ("re", "repair"), ("t", "transfer"), ("w", "wumi"),
    };

    /// <summary>素素串只支持这两张地图（与本地 maps key 一致）。</summary>
    private static readonly Dictionary<string, string> SupportedMaps = new()
    {
        ["100"] = "新芽山谷",
        ["101"] = "弗利斯城邦",
    };

    public const string UnsupportedMapMessage = "素素路线串只支持新芽山谷、弗利斯城邦两张地图";

    /// <summary>该地图能否用素素串表达（只有 100/101 有完整的 sid 编号）。</summary>
    public static bool SupportsMap(string? mapKey) => mapKey != null && SupportedMaps.ContainsKey(mapKey);

    public static bool LooksLike(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var value = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        return value.StartsWith("#", StringComparison.Ordinal);
    }

    private static string FamilyOfCode(string code)
    {
        foreach (var (c, family) in Families)
            if (string.Equals(c, code, StringComparison.OrdinalIgnoreCase)) return family;
        return "";
    }

    private static string CodeOfFamily(string family)
    {
        foreach (var (c, f) in Families)
            if (string.Equals(f, family, StringComparison.OrdinalIgnoreCase)) return c;
        // 未知分类：按规范算法取首字母 + 大写字母（兜底，正常数据走不到）
        var sb = new StringBuilder();
        if (family.Length > 0) sb.Append(char.ToLowerInvariant(family[0]));
        foreach (var ch in family) if (char.IsUpper(ch)) sb.Append(char.ToLowerInvariant(ch));
        return sb.Length > 0 ? sb.ToString() : "x";
    }

    // ==================== 分词：长度前缀 ====================

    /// <summary>按长度前缀取字段的分词器：文本字段 `N:内容`，其余读到下一个 `|`。</summary>
    private sealed class Reader
    {
        private readonly string _text;
        private int _pos;

        public Reader(string text) { _text = text; }

        public bool End => _pos >= _text.Length;

        public string? Next()
        {
            // 每个字段前面最多一个分隔符；空字段（连续 ||）会在下面按普通字段返回空串
            if (_pos < _text.Length && _text[_pos] == '|') _pos++;
            if (_pos >= _text.Length) return null;

            int start = _pos, i = _pos;
            while (i < _text.Length && _text[i] >= '0' && _text[i] <= '9') i++;
            if (i > start && i < _text.Length && _text[i] == ':')
            {
                int length = int.Parse(_text.AsSpan(start, i - start), CultureInfo.InvariantCulture);
                int bodyStart = i + 1;
                if (length < 0 || bodyStart + length > _text.Length)
                    throw new FormatException("长度前缀超出范围");
                var value = _text.Substring(bodyStart, length);
                _pos = bodyStart + length;
                return value;
            }

            int bar = _text.IndexOf('|', _pos);
            var plain = bar < 0 ? _text[_pos..] : _text.Substring(_pos, bar - _pos);
            _pos = bar < 0 ? _text.Length : bar;
            return plain;
        }

        /// <summary>看下一个字段但不消费。</summary>
        public string? Peek()
        {
            int save = _pos;
            var value = Next();
            _pos = save;
            return value;
        }
    }

    // ==================== 解码 ====================

    /// <summary>
    /// 解析素素串。任何结构性错误都抛 FormatException（调用方转成「这个文件不支持」）；
    /// 地图不支持、点位缺失这类可继续的问题写进 Warnings。
    /// </summary>
    public static SusuDecodeResult Decode(string text, Func<string, IReadOnlyList<MapMarker>>? loadMarkers = null)
    {
        var result = new SusuDecodeResult();
        if (string.IsNullOrWhiteSpace(text)) throw new FormatException("空串");
        loadMarkers ??= DataService.LoadMarkers;

        var reader = new Reader(text.Trim());
        var head = reader.Next();
        if (head == null || !head.StartsWith("#", StringComparison.Ordinal)) throw new FormatException("缺少分类代码表");
        var codes = head[1..].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(c => c.Trim()).ToArray();
        if (codes.Length == 0) throw new FormatException("分类代码表为空");

        while (true)
        {
            var name = reader.Next();
            if (name == null) break;
            var icon = reader.Next() ?? "";
            var desc = reader.Next() ?? "";
            var map = (reader.Next() ?? "").Trim();
            var mode = (reader.Next() ?? "").Trim();
            var countText = (reader.Next() ?? "").Trim();
            if (!int.TryParse(countText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int segmentCount) ||
                segmentCount < 0 || segmentCount > 500)
                throw new FormatException("路段数不合法");

            var route = new SusuDecoded { Name = name, Icon = icon, Desc = desc, Map = map, Mode = mode };
            // 每分类「上一个点位编号」，用于锯齿增量还原；每条路线重新从 0 起算
            var last = new long[codes.Length];
            for (int s = 0; s < segmentCount; s++)
            {
                var field = reader.Next() ?? throw new FormatException("路段数量不足");
                var segment = ParseSegment(field, codes, last);
                // 段名（#长度:内容）与尾注（$长度:BV号）都跟在路段后面
                while (true)
                {
                    var peek = reader.Peek();
                    if (peek == null) break;
                    if (peek.StartsWith("#", StringComparison.Ordinal) && segment.Name.Length == 0)
                    {
                        reader.Next();
                        segment.Name = ReadTextAfterMarker(peek, '#');
                        continue;
                    }
                    if (peek.StartsWith("$", StringComparison.Ordinal))
                    {
                        reader.Next();   // 尾注直接忽略
                        continue;
                    }
                    break;
                }
                route.Segments.Add(segment);
            }
            Convert(route, loadMarkers, result);
        }

        if (result.Routes.Count == 0 && result.Warnings.Count == 0)
            throw new FormatException("没有任何可导入的路线");
        return result;
    }

    /// <summary>取 `#6:路线1212` / `$12:BV...` 里标记之后的文本字段。</summary>
    private static string ReadTextAfterMarker(string field, char marker)
    {
        var body = field.TrimStart(marker);
        int colon = body.IndexOf(':');
        if (colon <= 0) return body;
        var lengthText = body[..colon];
        if (!int.TryParse(lengthText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int length)) return body[(colon + 1)..];
        var content = body[(colon + 1)..];
        return content.Length >= length ? content[..length] : content;
    }

    private static SusuDecodedSegment ParseSegment(string field, string[] codes, long[] last)
    {
        // 颜色码-点数:点位序列
        int dash = field.IndexOf('-');
        if (dash <= 0) throw new FormatException("路段缺少颜色码");
        var segment = new SusuDecodedSegment { Color = ParseColor(field[..dash]) };
        var rest = field[(dash + 1)..];
        int colon = rest.IndexOf(':');
        var countText = colon < 0 ? rest : rest[..colon];
        if (!int.TryParse(countText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) ||
            count < 0 || count > 5000)
            throw new FormatException("路段点数不合法");
        var payload = colon < 0 ? "" : rest[(colon + 1)..];
        if (payload.Length > 0)
        {
            var tokens = payload.Split(',', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length != count) throw new FormatException("路段点数与令牌数量不一致");
            int category = -1;
            foreach (var token in tokens)
            {
                var sidFamily = "";
                long number = DecodeToken(token, codes, ref category, last);
                if (category < 0 || category >= codes.Length) throw new FormatException("分类序号超出代码表");
                sidFamily = FamilyOfCode(codes[category]);
                if (sidFamily.Length == 0) throw new FormatException("未知分类短代码：" + codes[category]);
                segment.Sids.Add(sidFamily + "." + number.ToString(CultureInfo.InvariantCulture));
            }
        }
        return segment;
    }

    /// <summary>解一个点位令牌：可带 `@序号.`，主体是 base36 锯齿增量（可带 `~` 附加字段，忽略）。</summary>
    private static long DecodeToken(string token, string[] codes, ref int category, long[] last)
    {
        var body = token;
        int tilde = body.IndexOf('~');
        if (tilde >= 0) body = body[..tilde];
        if (body.Length == 0) throw new FormatException("空点位令牌");
        bool absolute = body[0] == '@';
        if (absolute)
        {
            int dot = body.IndexOf('.');
            if (dot < 2) throw new FormatException("分类前缀格式不对");
            category = (int)ParseBase36(body[1..dot]);
            if (category < 0 || category >= codes.Length) throw new FormatException("分类序号超出代码表");
            body = body[(dot + 1)..];
        }
        if (category < 0) throw new FormatException("首个点位缺少分类前缀");
        long decoded = UnZigZag(ParseBase36(body));
        // 带 @ 的令牌写的是该分类下的绝对编号（换分类时重新锚定）；不带 @ 的是相对上一个同分类点位的增量
        long number = absolute ? decoded : last[category] + decoded;
        last[category] = number;
        return number;
    }

    private static string ParseColor(string code)
    {
        if (code.StartsWith("~", StringComparison.Ordinal))
        {
            var rgb = code[1..];
            if (rgb.Length != 6 || !rgb.All(Uri.IsHexDigit)) throw new FormatException("颜色码格式不对");
            return "#" + rgb.ToLowerInvariant();
        }
        long index = ParseBase36(code);
        if (index < 0 || index >= Palette.Length) throw new FormatException("调色板下标超出范围");
        return Palette[index];
    }

    private static long ParseBase36(string text)
    {
        if (text.Length == 0) throw new FormatException("空数字");
        long value = 0;
        foreach (var ch in text.ToLowerInvariant())
        {
            int digit = ch switch
            {
                >= '0' and <= '9' => ch - '0',
                >= 'a' and <= 'z' => ch - 'a' + 10,
                _ => throw new FormatException("非法 base36 字符"),
            };
            value = value * 36 + digit;
            if (value > 1_000_000_000) throw new FormatException("数字过大");
        }
        return value;
    }

    private static long UnZigZag(long value) => (value & 1) == 0 ? value / 2 : -(value + 1) / 2;

    private static long ZigZag(long delta) => delta > 0 ? delta * 2 : (-delta) * 2 - 1;

    private static string ToBase36(long value)
    {
        if (value <= 0) return "0";
        var sb = new StringBuilder();
        while (value > 0)
        {
            int digit = (int)(value % 36);
            sb.Insert(0, (char)(digit < 10 ? '0' + digit : 'a' + digit - 10));
            value /= 36;
        }
        return sb.ToString();
    }

    /// <summary>把解出的中间结果落到本地点位（按 sid 命中），生成自定义路线。</summary>
    private static void Convert(SusuDecoded decoded, Func<string, IReadOnlyList<MapMarker>> loadMarkers, SusuDecodeResult result)
    {
        if (!SupportedMaps.TryGetValue(decoded.Map, out var mapName))
        {
            result.Warnings.Add($"路线「{decoded.Name}」的地图（{decoded.Map}）暂不支持导入，{UnsupportedMapMessage}");
            return;
        }
        var markers = loadMarkers(decoded.Map) ?? Array.Empty<MapMarker>();
        var bySid = new Dictionary<string, MapMarker>(StringComparer.Ordinal);
        foreach (var marker in markers)
            if (!string.IsNullOrEmpty(marker.Sid)) bySid[marker.Sid!] = marker;

        var scene = new CustomRouteScene();
        var route = new CustomRoute
        {
            Name = string.IsNullOrWhiteSpace(decoded.Name) ? "素素路线" : decoded.Name.Trim(),
            Color = decoded.Segments.FirstOrDefault()?.Color ?? Palette[0],
            Desc = decoded.Desc,
            Origin = "susudesu",
            OriginName = decoded.Name,
            OriginId = decoded.Map,
        };

        foreach (var segment in decoded.Segments)
        {
            var line = new List<double[]>();
            var resolved = new List<string>();
            foreach (var sid in segment.Sids)
            {
                if (!bySid.TryGetValue(sid, out var marker))
                {
                    result.Skipped++;
                    continue;
                }
                line.Add(new[] { marker.X, marker.Y, (double)marker.Id });
                resolved.Add(sid);
                if (!scene.Order.Contains(marker.Id)) scene.Order.Add(marker.Id);
            }
            if (line.Count < 2)
            {
                // 单点路段：折线模型要求每段 ≥2 点，点位留在 order、颜色与段名记进 Solos，
                // 这样导出时这一段还能原样写回去（色码、段名、点位都不丢）
                if (line.Count == 1)
                    scene.Solos.Add(new CustomRouteSoloSegment
                    {
                        Color = segment.Color,
                        Name = segment.Name,
                        Sid = resolved[0],
                    });
                continue;
            }
            scene.Lines.Add(line);
            scene.Groups.Add(new CustomRouteGroup
            {
                Id = "g" + (scene.Groups.Count + 1),
                Name = string.IsNullOrWhiteSpace(segment.Name) ? "路段 " + (scene.Lines.Count) : segment.Name,
                Color = segment.Color,
                Dashed = false,
                LineFrom = scene.Lines.Count - 1,
                LineTo = scene.Lines.Count,
            });
        }

        if (scene.Lines.Count == 0 && scene.Order.Count == 0)
        {
            result.Warnings.Add($"路线「{route.Name}」没有能在本地找到的点位，已跳过");
            return;
        }
        if (route.Color.Length == 0) route.Color = Palette[0];
        route.Scenes[decoded.Map] = scene;
        CustomRouteStore.Normalize(route);
        result.Routes.Add(route);
        _ = mapName;
    }

    // ==================== 编码（反向导出） ====================

    /// <summary>素素串导出结果：Text 为 null 表示没有一个点能写进素素串（外部点/无法对应 sid 的点）。</summary>
    public readonly record struct SusuEncoded(string? Text, int ExternalPoints, int Unresolved);

    /// <summary>把一条自定义路线导出成素素串（同一地图内；手工途经点无法用 sid 表示，会被略过）。</summary>
    public static string Encode(CustomRoute route, string mapKey, Func<string, IReadOnlyList<MapMarker>>? loadMarkers = null)
        => EncodeEx(route, mapKey, loadMarkers).Text
           ?? throw new InvalidOperationException("这条路线没有可导出的点位");

    /// <summary>导出 + 统计：外部点（id=0）跳过并计数，`|` 之外的点位也单独计数，绝不抛异常拖垮批量导出。</summary>
    public static SusuEncoded EncodeEx(CustomRoute route, string mapKey, Func<string, IReadOnlyList<MapMarker>>? loadMarkers = null)
    {
        if (route == null) throw new ArgumentNullException(nameof(route));
        if (!SupportedMaps.ContainsKey(mapKey)) throw new InvalidOperationException(UnsupportedMapMessage);
        if (!route.Scenes.TryGetValue(mapKey, out var scene) ||
            (scene.Lines.Count == 0 && scene.Solos.Count == 0))
            throw new InvalidOperationException("这条路线在当前地图上没有连线");

        var markers = (loadMarkers ?? DataService.LoadMarkers)(mapKey);
        var byId = markers.Where(m => !string.IsNullOrEmpty(m.Sid)).ToDictionary(m => m.Id);
        // 先把每条折线换成 sid 序列（外部点没有本地编号、找不到 sid 的点位都无法表达，跳过并计数）
        var lines = new List<(string Color, string Name, List<(string Code, long Number)> Points)>();
        var codes = new List<string>();
        int external = 0, unresolved = 0;
        foreach (var (line, index) in scene.Lines.Select((l, i) => (l, i)))
        {
            var group = scene.Groups.FirstOrDefault(g => index >= g.LineFrom && index < (g.LineTo == -1 ? scene.Lines.Count : g.LineTo));
            var points = new List<(string Code, long Number)>();
            foreach (var value in line)
            {
                if (value == null || value.Length < 3) { unresolved++; continue; }
                if (value[2] == 0) { external++; continue; }
                if (!byId.TryGetValue((long)value[2], out var marker)) { unresolved++; continue; }
                var token = SidToken(marker.Sid!, codes);
                if (token == null) { unresolved++; continue; }
                points.Add(token.Value);
            }
            if (points.Count < 2) continue;
            lines.Add((NormalizeColor(group?.Color ?? route.Color), group?.Name ?? "", points));
        }
        // 单点路段（导入时只留了点位没连线）也要原样写回去：段在、色码在、段名在、点位在
        foreach (var solo in scene.Solos)
        {
            var token = SidToken(solo.Sid ?? "", codes);
            if (token == null) continue;
            var color = NormalizeColor(string.IsNullOrWhiteSpace(solo.Color) ? route.Color : solo.Color);
            lines.Add((color, solo.Name ?? "", new List<(string Code, long Number)> { token.Value }));
        }
        if (lines.Count == 0) return new SusuEncoded(null, external, unresolved);

        var sb = new StringBuilder();
        sb.Append('#').Append(string.Join(',', codes));
        sb.Append('|').Append(Text(route.Name));
        sb.Append('|').Append(codes.Count > 0 ? codes[0] : "t");      // 图标：取首个分类短代码
        sb.Append('|').Append(Text(route.Desc ?? ""));
        sb.Append('|').Append(mapKey);
        sb.Append('|').Append("");                                   // 连线方式：空=自动（本期一律直线连接）
        sb.Append('|').Append(lines.Count.ToString(CultureInfo.InvariantCulture));
        sb.Append('|');
        var last = new Dictionary<string, long>(StringComparer.Ordinal);
        for (int i = 0; i < lines.Count; i++)
        {
            var (color, name, points) = lines[i];
            sb.Append(ColorCode(color)).Append('-').Append(points.Count.ToString(CultureInfo.InvariantCulture)).Append(':');
            string? previous = null;
            for (int p = 0; p < points.Count; p++)
            {
                var (code, number) = points[p];
                last.TryGetValue(code, out long baseline);
                if (p > 0) sb.Append(',');
                if (previous != code)
                {
                    // 换分类：写该分类下的绝对编号，解码端会把基线重新锚到这里
                    sb.Append('@').Append(ToBase36(codes.IndexOf(code))).Append('.');
                    sb.Append(ToBase36(ZigZag(number)));
                    previous = code;
                }
                else
                {
                    sb.Append(ToBase36(ZigZag(number - baseline)));
                }
                last[code] = number;
            }
            if (!string.IsNullOrWhiteSpace(name)) sb.Append('|').Append('#').Append(Text(name));
            sb.Append('|');
        }
        return new SusuEncoded(sb.ToString(), external, unresolved);
    }

    /// <summary>sid（如 boss.1001004）→ 分类短代码 + 编号；无法表达时返回 null。顺带登记短代码表。</summary>
    private static (string Code, long Number)? SidToken(string sid, List<string> codes)
    {
        int dot = sid.IndexOf('.');
        if (dot <= 0) return null;
        if (!long.TryParse(sid[(dot + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long number)) return null;
        var code = CodeOfFamily(sid[..dot]);
        if (!codes.Contains(code)) codes.Add(code);
        return (code, number);
    }

    /// <summary>长度前缀文本字段（内容里可以有 | : ,）。</summary>
    private static string Text(string value) =>
        value.Length.ToString(CultureInfo.InvariantCulture) + ":" + value;

    private static string NormalizeColor(string? color)
    {
        if (string.IsNullOrWhiteSpace(color) || color[0] != '#' || color.Length != 7) return Palette[0];
        return color.ToLowerInvariant();
    }

    private static string ColorCode(string color)
    {
        int index = Array.FindIndex(Palette, p => string.Equals(p, color, StringComparison.OrdinalIgnoreCase));
        return index >= 0 ? ToBase36(index) : "~" + color[1..].ToUpperInvariant();
    }
}