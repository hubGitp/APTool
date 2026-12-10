using System.Text;
using System.Text.Json.Nodes;
using XingYuan.Core;
using XingYuan.Core.Maps;

/// <summary>
/// 发行输入清单断言：零覆盖必须显式声明，陈旧、缺项、只剩少量高度的产物都要被拒绝；
/// 发布布局的地图目录解析到 worker/data/map 那一份。全部在临时目录里跑，不碰仓库内 data/map。
/// </summary>
internal static class MapReleaseAssertions
{
    public static void Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "xy-release-" + Guid.NewGuid().ToString("N"));
        try
        {
            RunCore(check, root);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* 清理失败无所谓 */ }
        }
    }

    private static void RunCore(Action<bool, string> check, string root)
    {
        // 两张夹具图：test-map 的 4 个点里 1 个带高度，flat-map 一个高度都没有（合法零覆盖）。
        var raw = Path.Combine(root, "raw");
        MapAssertions.WriteFixture(raw);
        CopyMap(raw, "test-map", "flat-map");
        AddHeight(Path.Combine(raw, "test-map", "points.json"), "p-boss", 12.5);
        var output = Path.Combine(root, "out");
        var imported = MapImporter.Import(new MapImportRequest(raw, output));
        check(imported.Count == 2, $"发行输入夹具导入 {imported.Count} 张图");

        IReadOnlyList<MapReleaseExpectation> declared =
        [
            new("test-map", 4, 1),
            new("flat-map", 4, 0, AllowZeroHeights: true),
        ];

        // 1. 清单文本可往返，且换行统一 LF（发布脚本与人工核对都读这一份）
        var text = MapRelease.Build(declared);
        var parsed = MapRelease.Parse(text);
        check(MapRelease.Build(parsed) == text && !text.Contains('\r'), "清单往返一致且换行统一 LF");
        check(parsed.Count == 2 && parsed.Single(e => e.MapId == "flat-map").AllowZeroHeights, "零覆盖图被显式声明");

        // 2. 结构错误当场拒绝，不能当成“零高度”放过去
        check(Throws(() => MapRelease.Parse(MapRelease.Build([new("a", 3, 0)])), "release-inputs-bad"),
            "零高度没写 allowZeroHeights → 拒绝");
        check(Throws(() => MapRelease.Parse(MapRelease.Build([new("a", 3, 5)])), "release-inputs-bad"),
            "高度多于点位 → 拒绝");
        check(Throws(() => MapRelease.Parse(MapRelease.Build([new("a", 3, 1), new("a", 3, 1)])), "release-inputs-bad"),
            "同一张图声明两次 → 拒绝");

        // 3. 与真实产物对齐：完全一致时零问题
        var consistent = MapRelease.Verify(output, declared);
        check(consistent.Count == 0, $"产物与发行输入清单一致（{string.Join(",", consistent.Select(i => i.Code).Distinct())}）");

        // 4. 陈旧、缺项、少量高度、未声明混入
        check(Codes(output, [new("test-map", 5, 1), new("flat-map", 4, 0, true)]).Contains("points-drift"),
            "点位对不上 → points-drift");
        check(Codes(output, [new("test-map", 4, 3), new("flat-map", 4, 0, true)]).Contains("height-low"),
            "高度只剩一部分 → height-low");
        check(Codes(output, [new("test-map", 4, 1), new("flat-map", 4, 2)]).Contains("height-missing"),
            "清单要高度、产物一个都没有 → height-missing");
        check(Codes(output, [new("test-map", 4, 0, AllowZeroHeights: true), new("flat-map", 4, 0, true)])
                .Contains("height-drift"),
            "声明零覆盖却带着高度 → height-drift");
        check(Codes(output, [new("test-map", 4, 1)]).Contains("map-undeclared"),
            "清单没声明的图混在产物里 → map-undeclared");
        check(Codes(output, [new("test-map", 4, 1), new("gone-map", 3, 1)]).Contains("map-missing"),
            "清单要的图不在产物里 → map-missing");

        // 5. 产物被改过：先由哈希拦住，不是“高度不够”糊过去
        var file = Path.Combine(output, "test-map.json");
        var bytes = File.ReadAllBytes(file);
        File.WriteAllText(file, Encoding.UTF8.GetString(bytes).Replace("12.5", "13.5", StringComparison.Ordinal),
            new UTF8Encoding(false));
        check(Codes(output, declared).Contains("package-drift"), "产物被改过 → package-drift");
        File.WriteAllBytes(file, bytes);
        check(MapRelease.Verify(output, declared).Count == 0, "还原字节后重新一致");
    }

    private static List<string> Codes(string output, IReadOnlyList<MapReleaseExpectation> expectations) =>
        [.. MapRelease.Verify(output, expectations).Select(issue => issue.Code)];

    private static bool Throws(Action action, string code)
    {
        try
        {
            action();
            return false;
        }
        catch (MapSourceException ex)
        {
            return ex.Code == code;
        }
    }

    /// <summary>给某个点补一个高度，造“有限高度”的样本。</summary>
    private static void AddHeight(string pointsPath, string pointId, double y)
    {
        var node = JsonNode.Parse(File.ReadAllText(pointsPath))!;
        foreach (var point in node["points"]!.AsArray().OfType<JsonObject>())
        {
            if (point["id"]?.GetValue<string>() == pointId) point["y"] = y;
        }

        File.WriteAllText(pointsPath, node.ToJsonString(), new UTF8Encoding(false));
    }

    /// <summary>复制一张夹具图并换 map id（造“旧数据混入”的样本）。</summary>
    private static void CopyMap(string raw, string from, string to)
    {
        var src = Path.Combine(raw, from);
        var dst = Path.Combine(raw, to);
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.GetFiles(src))
        {
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)));
        }

        var mapPath = Path.Combine(dst, "map.json");
        var map = JsonNode.Parse(File.ReadAllText(mapPath))!;
        map["map"] = to;
        File.WriteAllText(mapPath, map.ToJsonString(), new UTF8Encoding(false));
    }
}
