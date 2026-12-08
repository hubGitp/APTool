using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MapApp;

public class RouteImportResult
{
    public List<CustomRoute> Routes = new();
    /// <summary>可以直接展示给用户的中文错误，不含框架异常原文。</summary>
    public List<string> Errors = new();
    /// <summary>整个文件都识别不了：界面只提示一句话，内部细节已经写进日志。</summary>
    public bool Unsupported;
    /// <summary>APBetterMap 常把同一段笔画写两遍：导入时合并的重复笔画条数（进导入预览）。</summary>
    public int MergedStrokes;
}

public static class RouteIO
{
    private const int Limit = 2 * 1024 * 1024;
    /// <summary>文件级失败的统一文案（P0：导入失败只提示这一句，细节只进日志）。</summary>
    public const string UnsupportedMessage = "这个文件不支持";
    private const string InvalidCode = "分享码无效或不完整";
    private const string UnsupportedMap = "该地图暂不支持导入外部路线（仅支持新芽山谷、弗利斯城邦）";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    /// <summary>文件格式层面的失败，message 是能直接给用户看的中文。</summary>
    private sealed class RouteFileException : Exception
    {
        public RouteFileException(string message) : base(message) { }
    }

    public static RouteImportResult Read(string path)
    {
        var result = new RouteImportResult();
        string text;
        try
        {
            using var stream = File.OpenRead(path);
            text = Utf8.GetString(ReadLimited(stream)).TrimStart('﻿').Trim();
        }
        catch (Exception ex)
        {
            if (!File.Exists(path))
            {
                AppLog.Error("route", ex, "路线文件不存在或打不开：" + path);
                result.Errors.Add("找不到这个路线文件");
                return result;
            }
            return UnsupportedResult(result, ex, "读取路线文件失败：" + path);
        }

        if (text.StartsWith("APBR1:", StringComparison.Ordinal)) return DecodeShareCode(text);
        // 素素路线串（纯文本、以 # 开头的分类代码表打头）：与 JSON 分流，编排在 SusuCodec 里
        if (SusuCodec.LooksLike(text)) return ReadSusuText(text, result);

        try
        {
            using var doc = JsonDocument.Parse(text);
            ReadJson(doc.RootElement, path, result);
            if (result.Routes.Count == 0 && result.Errors.Count == 0)
                return UnsupportedResult(result, null, "路线文件里没有可导入的路线：" + path);
        }
        catch (RouteFileException ex)
        {
            // 地图不支持之类能说清原因的，照原文提示；其余格式问题统一一句话。
            if (ex.Message == UnsupportedMap)
            {
                AppLog.Error("route", ex, "路线文件使用了暂不支持的地图：" + path);
                result.Routes.Clear();
                result.Errors.Clear();
                result.Errors.Add(UnsupportedMap);
                return result;
            }
            return UnsupportedResult(result, ex, "路线文件格式不受支持：" + path);
        }
        catch (Exception ex)
        {
            // JsonException / KeyNotFoundException / InvalidOperationException 等框架原文都是英文，
            // 只能进日志；界面上永远是中文的一句话。
            return UnsupportedResult(result, ex, "路线文件无法解析：" + path);
        }
        return result;
    }

    /// <summary>粘贴文本入口：分享码 / 素素路线串都走这里，认不出来只回一句中文。</summary>
    public static RouteImportResult DecodeText(string? text)
    {
        var parsed = RoutePasteParser.Classify(text);
        if (parsed.Kind == RoutePasteKind.ShareCode) return DecodeShareCode(parsed.Text);
        if (parsed.Kind == RoutePasteKind.Susu)
        {
            var susu = new RouteImportResult();
            var result = ReadSusuText(parsed.Text, susu);
            if (result.Routes.Count > 0) return result;
            result.Errors.Clear();
            result.Errors.Add(RoutePasteParser.UnknownMessage);
            result.Unsupported = true;
            return result;
        }
        var empty = new RouteImportResult();
        if (parsed.Kind == RoutePasteKind.Empty) { empty.Errors.Add(RoutePasteParser.EmptyMessage); return empty; }
        empty.Errors.Add(RoutePasteParser.UnknownMessage);
        empty.Unsupported = true;
        return empty;
    }

    public static RouteImportResult DecodeShareCode(string text)
    {
        var result = new RouteImportResult();
        try
        {
            if (text == null || text.Length > 2000 || !text.StartsWith("APBR1:", StringComparison.Ordinal))
                throw new RouteFileException(InvalidCode);
            var payload = text[6..];
            if (!Regex.IsMatch(payload, @"\A[A-Za-z0-9_-]+\z") || payload.Length % 4 == 1)
                throw new RouteFileException(InvalidCode);
            var base64 = payload.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight((base64.Length + 3) / 4 * 4, '=');
            using var input = new MemoryStream(Convert.FromBase64String(base64));
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var doc = JsonDocument.Parse(Utf8.GetString(ReadLimited(zlib)));
            var route = FromApb(doc.RootElement, true, result);
            Add(result, route, route.Name);
            if (result.Errors.Count != 0) result.Errors.Insert(0, InvalidCode);
        }
        catch (Exception ex)
        {
            // 分享码是用户手抄/粘贴的，任何解不开的情况都只回一句中文，原因写日志。
            AppLog.Error("route", ex, "分享码解析失败");
            result.Routes.Clear();
            result.Errors.Clear();
            result.Errors.Add(InvalidCode);
        }
        return result;
    }

    public static void Write(string path, List<CustomRoute> routes)
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        File.WriteAllText(path, JsonSerializer.Serialize(new { schemaVersion = 1, routes }, options), new UTF8Encoding(false));
    }

    /// <summary>素素路线串：解码后按本地点位 sid 落到 id，缺失点位跳过并计数。</summary>
    private static RouteImportResult ReadSusuText(string text, RouteImportResult result)
    {
        try
        {
            var decoded = SusuCodec.Decode(text);
            foreach (var route in decoded.Routes)
            {
                var errors = CustomRouteStore.Validate(route);
                if (errors.Count == 0) result.Routes.Add(route);
                else result.Errors.Add("路线「" + route.Name + "」：" + string.Join("；", errors));
            }
            result.Errors.AddRange(decoded.Warnings);
            if (decoded.Skipped > 0) result.Errors.Add($"跳过 {decoded.Skipped} 个本地没有的点位");
            if (result.Routes.Count == 0 && result.Errors.Count == 0)
                return UnsupportedResult(result, null, "素素路线串里没有可导入的路线");
            return result;
        }
        catch (Exception ex)
        {
            return UnsupportedResult(result, ex, "素素路线串解析失败");
        }
    }

    private static RouteImportResult UnsupportedResult(RouteImportResult result, Exception? ex, string context)
    {
        AppLog.Error("route", ex, context);
        result.Routes.Clear();
        result.Errors.Clear();
        result.Errors.Add(UnsupportedMessage);
        result.Unsupported = true;
        return result;
    }

    private static void ReadJson(JsonElement root, string path, RouteImportResult result)
    {
        // 1) 自有格式：{ schemaVersion: 1, routes: [...] }
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("schemaVersion", out var version))
        {
            int schema = version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out var v) ? v : 0;
            if (schema != 1) throw new RouteFileException("不支持的自有格式版本");
            if (!root.TryGetProperty("routes", out var routes) || routes.ValueKind != JsonValueKind.Array)
                throw new RouteFileException("自有格式缺少路线列表");
            int i = 0;
            foreach (var item in routes.EnumerateArray())
            {
                var label = "第" + ++i + "条路线";
                try { Add(result, item.Deserialize<CustomRoute>()!, label); }
                catch (Exception ex)
                {
                    AppLog.Error("route", ex, "解析自有格式路线失败：" + label);
                    result.Errors.Add(label + "：内容不完整，无法导入");
                }
            }
            return;
        }

        // 2) 竞品 .apbroute.json
        if (path.EndsWith(".apbroute.json", StringComparison.OrdinalIgnoreCase) ||
            (root.ValueKind == JsonValueKind.Object && (root.TryGetProperty("app", out _) || root.TryGetProperty("strokes", out _))))
        {
            Add(result, FromApb(root, false, result), "外部路线");
            return;
        }

        // 3) 素素站点导出（markers/segs）
        bool siteShaped = root.ValueKind == JsonValueKind.Object &&
            (root.TryGetProperty("markers", out _) || root.TryGetProperty("segs", out _));
        if (siteShaped || root.ValueKind == JsonValueKind.Array)
        {
            var items = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToArray() : new[] { root };
            int i = 0;
            foreach (var item in items)
            {
                var label = "第" + ++i + "条路线";
                try { Add(result, FromSusu(item, result), label); }
                catch (RouteFileException) { throw; }
                catch (Exception ex)
                {
                    AppLog.Error("route", ex, "解析站点路线失败：" + label);
                    result.Errors.Add(label + "：内容不完整，无法导入");
                }
            }
            return;
        }

        throw new RouteFileException("既不是自有格式，也不是支持的外部格式");
    }

    private static byte[] ReadLimited(Stream stream)
    {
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = stream.Read(buffer, 0, Math.Min(buffer.Length, Limit + 1 - (int)output.Length))) > 0)
        {
            output.Write(buffer, 0, count);
            if (output.Length > Limit) throw new FormatException("路线文件超过2MB");
        }
        return output.ToArray();
    }

    private static string Str(JsonElement value, string key, string fallback = "")
        => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var field) &&
           field.ValueKind == JsonValueKind.String
            ? field.GetString() ?? fallback
            : fallback;

    private static string Color(string value)
        => Regex.IsMatch(value, @"\A#[0-9a-fA-F]{6}\z") ? value : "#7fb8ff";

    private static double Number(JsonElement value)
        => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var d) && double.IsFinite(d)
            ? d
            : throw new RouteFileException("外部路线坐标格式不对");

    private static void Add(RouteImportResult result, CustomRoute route, string label)
    {
        var errors = CustomRouteStore.Validate(route);
        if (errors.Count == 0) result.Routes.Add(route);
        else result.Errors.Add(label + "：" + string.Join("；", errors));
    }

    private static CustomRoute FromApb(JsonElement root, bool delta, RouteImportResult? result = null)
    {
        if (Str(root, "app") != "APbetterMap" || Str(root, "kind") != "route" ||
            root.ValueKind != JsonValueKind.Object)
            throw new RouteFileException("不是 APbetterMap 路线文件");
        int version = root.TryGetProperty("version", out var ver) &&
                      ver.ValueKind == JsonValueKind.Number && ver.TryGetInt32(out var v) ? v : 0;
        if (version is not (1 or 2)) throw new RouteFileException("外部路线版本不支持");
        var region = Str(root, "region", "");
        var mapKey = region switch { "xysg" => "100", "fls" => "101", _ => throw new RouteFileException(UnsupportedMap) };
        if (!DataService.MapOrder.TryGetValue(mapKey, out var mapInfo))
            throw new RouteFileException("缺少地图数据，无法换算外部路线坐标");
        if (!root.TryGetProperty("strokes", out var strokes) || strokes.ValueKind != JsonValueKind.Array)
            throw new RouteFileException("外部路线缺少笔画数据");
        if (strokes.GetArrayLength() > 300) throw new RouteFileException("外部路线笔画超过 300 条");
        var size = mapInfo.Size;
        var scale = size / 8192.0;
        // 真实文件里 name 经常是空串（用户导出时没起名），这里补一个默认名，否则校验直接判不合法
        var name = Str(root, "name").Trim();
        if (name.Length == 0) name = "外部路线";
        if (name.Length > 100) name = name[..100];
        var route = new CustomRoute
        {
            Name = name, Color = "#7fb8ff", Origin = "apbroute",
            OriginName = Str(root, "name"), OriginId = region, Desc = Str(root, "description")
        };
        var scene = new CustomRouteScene();
        route.Scenes.Add(mapKey, scene);
        // APBetterMap 导出时会把同一段笔画上下写两遍（label/颜色/坐标序列完全一致，只有 id 不同），
        // 按「坐标序列 + 颜色 + label」去重，避免图上叠两条线、列表点数翻倍。
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int markNo = 0;
        foreach (var stroke in strokes.EnumerateArray())
        {
            if (stroke.ValueKind != JsonValueKind.Object ||
                !stroke.TryGetProperty("points", out var points) || points.ValueKind != JsonValueKind.Array)
                throw new RouteFileException("外部路线笔画格式不对");
            if (points.GetArrayLength() > 3000) throw new RouteFileException("笔画点数超过 3000");
            var line = new List<double[]>();
            double x = 0, y = 0;
            foreach (var point in points.EnumerateArray())
            {
                if (point.ValueKind != JsonValueKind.Array || point.GetArrayLength() != 2)
                    throw new RouteFileException("外部路线坐标必须为二维");
                double px = Number(point[0]);
                double py = Number(point[1]);
                if (delta) { px = Math.Round(px); py = Math.Round(py); }
                x = delta ? x + px : px;
                y = delta ? y + py : py;
                if (!double.IsFinite(x) || !double.IsFinite(y)) throw new RouteFileException("坐标不是有限数");
                line.Add(new[] { Math.Clamp(x * scale, 0, size), Math.Clamp(y * scale, 0, size), 0.0 });
            }
            var color = Color(Str(stroke, "color"));
            var label = Str(stroke, "label");
            var key = label + "|" + color + "|" + string.Join(";", line.Select(p =>
                p[0].ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "," +
                p[1].ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)));
            if (!seen.Add(key))
            {
                if (result != null) result.MergedStrokes++;
                continue;
            }
            scene.Groups.Add(new CustomRouteGroup
            {
                Id = "g" + (scene.Groups.Count + 1), Name = label, Color = color,
                LineFrom = scene.Lines.Count, LineTo = scene.Lines.Count + 1
            });
            scene.Lines.Add(line);
            if (scene.Lines.Count == 1) route.Color = color;
            // 拐点即点位：外部路线本来只有纯坐标，这里给每个顶点补一条手工点元信息，
            // 于是自动获得地图编号徽标、详情里改名/标记、以及追踪站序列（沿用 CustomRouteMark）。
            for (int i = 0; i < line.Count; i++)
                scene.Marks.Add(new CustomRouteMark
                {
                    Line = scene.Lines.Count - 1,
                    Index = i,
                    Name = "途经点 " + (++markNo).ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }
        return route;
    }

    /// <summary>外部路线（顶点 id=0 的纯坐标）去重后的不重复拐点数：列表文案与导出提示都用它。</summary>
    public static int CountExternalPoints(CustomRoute route, string mapKey)
    {
        if (route.Scenes == null || !route.Scenes.TryGetValue(mapKey, out var scene)) return 0;
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in scene.Lines)
            foreach (var p in line)
                if (p.Length >= 3 && p[2] == 0) set.Add(PointKey(p[0], p[1]));
        return set.Count;
    }

    /// <summary>整条路线只有纯坐标点（没有本地编号、没有手工点）：素素串没法表示，导出选项要说明原因。</summary>
    public static bool IsPureExternal(CustomRoute route, string mapKey)
    {
        if (route.Scenes == null || !route.Scenes.TryGetValue(mapKey, out var scene)) return false;
        bool any = false;
        foreach (var line in scene.Lines)
            foreach (var p in line)
            {
                if (p.Length < 3 || p[2] != 0) return false;
                any = true;
            }
        return any && scene.Order.Count == 0 && scene.Solos.Count == 0;
    }

    /// <summary>供外部点渲染层取用：每个顶点一次（跨段共点只算第一次），颜色取所在段。</summary>
    public static List<(double X, double Y, string Color)> ExternalVertices(CustomRoute route, string mapKey)
    {
        var dots = new List<(double, double, string)>();
        if (route.Scenes == null || !route.Scenes.TryGetValue(mapKey, out var scene)) return dots;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < scene.Lines.Count; i++)
        {
            var line = scene.Lines[i];
            var group = scene.Groups.FirstOrDefault(g => g.LineFrom <= i && i < g.LineTo);
            string color = string.IsNullOrEmpty(group?.Color) ? route.Color : group!.Color;
            foreach (var p in line)
            {
                if (p.Length < 3 || p[2] != 0) continue;
                if (!seen.Add(PointKey(p[0], p[1]))) continue;
                dots.Add((p[0], p[1], color));
            }
        }
        return dots;
    }

    private static string PointKey(double x, double y) =>
        Math.Round(x, 2).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "," +
        Math.Round(y, 2).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    private static CustomRoute FromSusu(JsonElement root, RouteImportResult result)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("markers", out var markers) || markers.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("segs", out var segs) || segs.ValueKind != JsonValueKind.Object)
            throw new RouteFileException("站点路线缺少 markers/segs");
        var route = new CustomRoute
        {
            Name = Str(root, "name"), Color = Str(root, "color"), Origin = "susudesu",
            OriginId = Str(root, "key"), OriginName = Str(root, "name")
        };
        var keys = markers.EnumerateObject().Select(p => p.Name)
            .Concat(segs.EnumerateObject().Select(p => p.Name)).Distinct();
        int groupId = 0;
        foreach (var key in keys)
        {
            if (!DataService.MapOrder.ContainsKey(key))
            {
                result.Errors.Add("警告：路线「" + route.Name + "」跳过未知地图 " + key);
                continue;
            }
            var scene = new CustomRouteScene();
            if (segs.TryGetProperty(key, out var segments) && segments.ValueKind == JsonValueKind.Array)
                foreach (var seg in segments.EnumerateArray())
                {
                    if (seg.ValueKind != JsonValueKind.Object ||
                        !seg.TryGetProperty("lines", out var lines) || lines.ValueKind != JsonValueKind.Array)
                        throw new RouteFileException("站点路线缺少折线数据");
                    int from = scene.Lines.Count;
                    scene.Lines.AddRange(lines.Deserialize<List<List<double[]>>>()
                        ?? throw new RouteFileException("折线不能为空"));
                    if (seg.TryGetProperty("order", out var order) && order.ValueKind == JsonValueKind.Array)
                        scene.Order.AddRange(order.Deserialize<List<long>>() ?? new());
                    scene.Groups.Add(new CustomRouteGroup
                    {
                        Id = "g" + ++groupId, Name = Str(seg, "name"), Color = Str(seg, "color"),
                        Dashed = seg.TryGetProperty("dashed", out var dashed) && dashed.ValueKind == JsonValueKind.True,
                        LineFrom = from, LineTo = scene.Lines.Count
                    });
                }
            if (scene.Order.Count == 0 && markers.TryGetProperty(key, out var ids) && ids.ValueKind == JsonValueKind.Array)
                scene.Order.AddRange(ids.Deserialize<List<long>>() ?? new());
            route.Scenes.Add(key, scene);
        }
        return route;
    }
}