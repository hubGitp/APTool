using System.IO;

using XingYuan.Core.Maps;

/// <summary>
/// C3 断言：自定义路线的组装校验、JSON 往返、文件往返、分享码往返与篡改检测。
/// 用现造的站点，不依赖任何外部数据；临时文件只写系统临时目录。
/// </summary>
internal static class MapRouteAssertions
{
    public static void Run(Action<bool, string> check)
    {
        CreateRules(check);
        JsonRoundTrip(check);
        JsonFailures(check);
        FileRoundTrip(check);
        ShareCodes(check);
        ShareCodeFailures(check);
    }

    private static List<MapRouteStop> Stops(int count)
    {
        var stops = new List<MapRouteStop>(count);
        for (var i = 0; i < count; i++)
        {
            stops.Add(new MapRouteStop("m" + i, "第" + (i + 1) + "号采集点", (i * 12.5) - 300, (i * -8.25) + 120));
        }

        return stops;
    }

    private static void CreateRules(Action<bool, string> check)
    {
        var ok = MapRouteFile.TryCreate("  采集线  ", "100", Stops(3), out var route, out var reason);
        check(ok, "三条站点能组出一条路线：" + reason);
        check(route is { Schema: 1 } && route.Name == "采集线" && route.MapId == "100" && route.Stops.Count == 3,
            "路线带上版本号 1，名字去掉了两头空格，地图编号与站点数都对");

        check(!MapRouteFile.TryCreate("x", "100", new List<MapRouteStop>(), out _, out var emptyReason)
              && emptyReason.Contains("站点", StringComparison.Ordinal),
            "没有站点时拒绝并说清原因：" + emptyReason);

        check(!MapRouteFile.TryCreate("x", " ", Stops(2), out _, out var mapReason)
              && mapReason.Contains("地图", StringComparison.Ordinal),
            "没写地图编号时拒绝并说清原因：" + mapReason);

        check(!MapRouteFile.TryCreate("x", "100", Stops(MapRouteFile.MaxStops + 1), out _, out var manyReason)
              && manyReason.Contains("500", StringComparison.Ordinal),
            "站点超过上限 500 时拒绝并带上限数字：" + manyReason);

        check(MapRouteFile.TryCreate("x", "100", Stops(MapRouteFile.MaxStops), out var full, out _)
              && full!.Stops.Count == MapRouteFile.MaxStops,
            "正好 500 站是允许的（边界不误杀）");

        var bad = new List<MapRouteStop> { new("m1", "坏点", double.NaN, 0) };
        check(!MapRouteFile.TryCreate("x", "100", bad, out _, out var nanReason)
              && nanReason.Contains("坐标", StringComparison.Ordinal),
            "坐标不是有效数字时拒绝：" + nanReason);

        check(MapRouteFile.TryCreate("", "100", Stops(1), out var unnamed, out _)
              && unnamed!.Name == MapRouteFile.DefaultName,
            "没起名时用默认名，不写空串进文件");
    }

    private static void JsonRoundTrip(Action<bool, string> check)
    {
        MapRouteFile.TryCreate("新芽山谷采集线", "100", Stops(4), out var route, out _);
        var json = route!.ToJson();

        check(json.StartsWith('{') && json.Contains("\"schema\": 1,", StringComparison.Ordinal),
            "导出的 JSON 带 schema 1");
        check(json.Contains("\n  \"name\"", StringComparison.Ordinal),
            "缩进是两空格，人能看懂");
        check(string.Equals(json, route.ToJson(), StringComparison.Ordinal),
            "同一路线两次导出字节一致");

        check(MapRouteFile.TryParseJson(json, out var back, out var reason), "读回自己写的 JSON：" + reason);
        check(back!.Name == route.Name && back.MapId == route.MapId && back.Stops.Count == route.Stops.Count,
            "名称、地图编号、站点数原样回来");

        var same = true;
        for (var i = 0; i < route.Stops.Count; i++)
        {
            if (!string.Equals(route.Stops[i].MarkerId, back.Stops[i].MarkerId, StringComparison.Ordinal)
                || !string.Equals(route.Stops[i].Name, back.Stops[i].Name, StringComparison.Ordinal)
                || Math.Abs(route.Stops[i].WorldX - back.Stops[i].WorldX) > 1e-9
                || Math.Abs(route.Stops[i].WorldZ - back.Stops[i].WorldZ) > 1e-9)
            {
                same = false;
                break;
            }
        }

        check(same, "每一站的编号、名称、世界坐标逐个对上");

        var unicode = new List<MapRouteStop> { new("m1", "狼嚎平原·星脉节点（北）", -227.3, -602.8) };
        MapRouteFile.TryCreate("带表情的名字 🗺️", "701", unicode, out var fancy, out _);
        MapRouteFile.TryParseJson(fancy!.ToJson(), out var fancyBack, out _);
        check(fancyBack!.Name == fancy.Name && fancyBack.Stops[0].Name == unicode[0].Name,
            "中文与表情符号进出 JSON 都不变形");
    }

    private static void JsonFailures(Action<bool, string> check)
    {
        check(!MapRouteFile.TryParseJson("", out _, out var emptyReason) && emptyReason.Contains("空", StringComparison.Ordinal),
            "空文本拒绝并说清原因：" + emptyReason);

        check(!MapRouteFile.TryParseJson("{ 这不是 json }", out _, out var badReason)
              && badReason.Contains("JSON", StringComparison.Ordinal),
            "不是 JSON 时拒绝并说清原因：" + badReason);

        check(!MapRouteFile.TryParseJson("{\"schema\": 2, \"name\": \"x\", \"mapId\": \"100\"}", out _, out var newReason)
              && newReason.Contains("比本软件新", StringComparison.Ordinal),
            "版本比本软件新时拒绝并提示升级：" + newReason);

        check(!MapRouteFile.TryParseJson("{\"name\": \"x\", \"mapId\": \"100\"}", out _, out var noSchema)
              && noSchema.Contains("版本号", StringComparison.Ordinal),
            "没写版本号时拒绝：" + noSchema);

        check(!MapRouteFile.TryParseJson("{\"schema\": 1, \"mapId\": \"100\", \"stops\": 5}", out _, out var notArray)
              && notArray.Contains("数组", StringComparison.Ordinal),
            "站点不是数组时拒绝：" + notArray);

        check(!MapRouteFile.TryParseJson(
                  "{\"schema\": 1, \"name\": \"x\", \"mapId\": \"100\", \"stops\": [{\"markerId\": \"m1\", \"name\": \"a\"}]}",
                  out _,
                  out var noCoord)
              && noCoord.Contains("坐标", StringComparison.Ordinal),
            "站点缺世界坐标时拒绝：" + noCoord);

        check(!MapRouteFile.TryParseJson("[1, 2, 3]", out _, out var notObject)
              && notObject.Contains("对象", StringComparison.Ordinal),
            "顶层不是对象时拒绝：" + notObject);
    }

    private static void FileRoundTrip(Action<bool, string> check)
    {
        var directory = Path.Combine(Path.GetTempPath(), "xingyuan-route-" + Guid.NewGuid().ToString("N")[..8]);
        var first = Path.Combine(directory, "route.json");
        var second = Path.Combine(directory, "again.json");
        try
        {
            MapRouteFile.TryCreate("文件往返线", "200", Stops(3), out var route, out _);
            check(route!.TrySaveFile(first, out var saveReason), "能存成文件：" + saveReason);
            check(File.Exists(first), "文件确实落盘了");

            var bytes = File.ReadAllBytes(first);
            check(bytes.Length > 2 && bytes[0] == (byte)'{' && bytes[1] == (byte)'\n',
                "文件是 UTF-8 无 BOM、直接以 JSON 开头");

            check(MapRouteFile.TryLoadFile(first, out var loaded, out var loadReason), "能读回文件：" + loadReason);
            check(loaded!.Name == route.Name && loaded.Stops.Count == route.Stops.Count,
                "读回的名称与站点数一致");

            check(route.TrySaveFile(second, out _) && File.ReadAllBytes(second).AsSpan().SequenceEqual(bytes),
                "同一路线写两次，文件内容字节一致");

            check(!MapRouteFile.TryLoadFile(Path.Combine(directory, "nope.json"), out _, out var missingReason)
                  && missingReason.Contains("读不到", StringComparison.Ordinal),
                "文件不存在时给中文原因：" + missingReason);
        }
        finally
        {
            try
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
            catch (IOException)
            {
                // 临时目录删不掉不影响结论。
            }
        }
    }

    private static void ShareCodes(Action<bool, string> check)
    {
        MapRouteFile.TryCreate("分享线", "100", Stops(20), out var route, out _);
        var code = route!.ToShareCode();

        check(code.StartsWith(MapRouteFile.SharePrefix, StringComparison.Ordinal),
            "分享码以 XRL1. 开头（带版本）");
        check(code.Length < 2000, $"20 站的分享码够短，实际 {code.Length} 个字符");

        check(MapRouteFile.TryDecodeShareCode(code, out var back, out var reason), "分享码能还原：" + reason);
        check(back!.Name == route.Name && back.MapId == route.MapId && back.Stops.Count == route.Stops.Count,
            "还原后的名称、地图编号、站点数一致");

        var same = true;
        for (var i = 0; i < route.Stops.Count; i++)
        {
            if (back.Stops[i] != route.Stops[i])
            {
                same = false;
                break;
            }
        }

        check(same, "每一站的编号、名称、坐标逐个对上");

        check(MapRouteFile.TryDecodeShareCode("  " + code + "  ", out _, out _),
            "分享码两头带空格也认（聊天软件经常多贴空格）");

        var other = MapRouteFile.TryCreate("另一条", "100", Stops(2), out var otherRoute, out _);
        check(other && otherRoute!.ToShareCode() != code, "不同路线的分享码不一样");

        MapRouteFile.TryCreate("", "100", Stops(1), out var tiny, out _);
        check(tiny!.ToShareCode().Length < 400, "只有一站时分享码更短");
    }

    private static void ShareCodeFailures(Action<bool, string> check)
    {
        check(!MapRouteFile.TryDecodeShareCode(null, out _, out var nullReason)
              && nullReason.Contains("空", StringComparison.Ordinal),
            "空分享码拒绝：" + nullReason);

        check(!MapRouteFile.TryDecodeShareCode("XRK1.abcdef.12345678", out _, out var prefixReason)
              && prefixReason.Contains("前缀", StringComparison.Ordinal),
            "前缀不对时拒绝：" + prefixReason);

        check(!MapRouteFile.TryDecodeShareCode("XRL1.", out _, out var bareReason)
              && bareReason.Contains("不完整", StringComparison.Ordinal),
            "只有前缀时拒绝：" + bareReason);

        MapRouteFile.TryCreate("篡改线", "100", Stops(3), out var route, out _);
        var code = route!.ToShareCode();

        var tampered = code[..^1] + (code[^1] == '0' ? '1' : '0');
        check(!MapRouteFile.TryDecodeShareCode(tampered, out _, out var tamperReason),
            "改一个校验位就还原不了：" + tamperReason);

        var truncated = code[..^9] + ".00000000";
        check(!MapRouteFile.TryDecodeShareCode(truncated, out _, out var cutReason),
            "内容截断后校验不过：" + cutReason);

        var garbage = MapRouteFile.SharePrefix + "!!!这不是码!!!.12345678";
        check(!MapRouteFile.TryDecodeShareCode(garbage, out _, out var garbageReason),
            "乱填内容时拒绝并给原因：" + garbageReason);

        // 载荷换成另一条路线的、校验位沿用本条：必须拦住，不能「解压成功就当通过」。
        var head = code[..code.LastIndexOf('.')];
        check(!MapRouteFile.TryDecodeShareCode(head + "." + new string('a', 8), out _, out var mixReason),
            "载荷与校验位拼错时拒绝：" + mixReason);
    }
}
