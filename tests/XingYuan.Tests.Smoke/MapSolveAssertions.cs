using System.Text;
using XingYuan.Core.Maps;

/// <summary>
/// C4：徽标解法数据（<c>data/map/solves/&lt;地图&gt;.json</c>）的格式校验与示例文件核对。
/// 所有断言都只依赖仓库内的示例数据，不依赖外部目录。
/// </summary>
internal static class MapSolveAssertions
{
    public static void Run(Action<bool, string> check)
    {
        GridRules(check);
        BookParsing(check);
        FailurePaths(check);
        FileRoundTrip(check);
        SampleFile(check);
    }

    private static void GridRules(Action<bool, string> check)
    {
        var grid = MapSolveGrid.TryCreate(new[] { "S..", ".X.", "..G" }, out var made, out var why);
        check(grid, $"法 方格图三行等宽可以通过（{why}）");
        check(made is { Width: 3, Height: 3 }, "法 方格图尺寸按行列算对");
        check(made!.At(1, 1) == 'X', "法 方格图取格字符对得上");
        check(made.At(9, 9) == ' ', "法 方格图越界取格返回空格");

        check(!MapSolveGrid.TryCreate(new[] { "S..", ".." }, out _, out var ragged) && ragged.Contains("宽度", StringComparison.Ordinal),
            "法 行宽不一致时必须拒绝并说宽度不一致");
        check(!MapSolveGrid.TryCreate(new[] { "S.Q" }, out _, out var unknown) && unknown.Contains("不认识", StringComparison.Ordinal),
            "法 出现不认识的符号必须拒绝");
        check(!MapSolveGrid.TryCreate(Array.Empty<string>(), out _, out var empty) && empty.Contains("空的", StringComparison.Ordinal),
            "法 空方格图必须拒绝");
        check(!MapSolveGrid.TryCreate(new[] { new string('S', MapSolveGrid.MaxSide + 1) }, out _, out var wide) &&
              wide.Contains("列数", StringComparison.Ordinal),
            "法 超过 64 列必须拒绝");
        var tall = Enumerable.Repeat("S", MapSolveGrid.MaxSide + 1).ToArray();
        check(!MapSolveGrid.TryCreate(tall, out _, out var high) && high.Contains("行数", StringComparison.Ordinal),
            "法 超过 64 行必须拒绝");

        check(MapSolveKinds.TryParse("pushbox", out var push) && push == MapSolveKind.Pushbox, "法 解法类型 pushbox 解析对");
        check(MapSolveKinds.TryParse("ALTAR", out var altar) && altar == MapSolveKind.Altar, "法 解法类型大小写不敏感");
        check(!MapSolveKinds.TryParse("puzzle", out _), "法 不认识的解法类型拒绝");
        check(MapSolveKinds.ToChinese(MapSolveKind.Challenge).Length == 4, "法 解法类型有中文名");
    }

    private static void BookParsing(Action<bool, string> check)
    {
        var json = """
        {
          "schema": 1,
          "mapId": "900",
          "source": "示例",
          "solves": [
            { "pointId": "1", "kind": "challenge", "title": "", "grid": { "rows": ["S.G"] } },
            { "pointId": "2", "kind": "altar", "note": "转两下", "grid": { "rows": ["P.P", "S.."] },
              "steps": [ { "label": "1", "col": 0, "row": 0 }, { "label": "2", "col": 2, "row": 0 } ] },
            { "pointId": "3", "kind": "pushbox", "grid": { "rows": ["OG", "S."] }, "steps": [ { "col": 1, "row": 0 } ] }
          ]
        }
        """;

        check(MapSolveBook.TryParseJson(json, out var book, out var why), $"法 合法解法文件解析通过（{why}）");
        check(book is { Count: 3, MapId: "900" }, "法 解法条数与地图编号解析对");
        check(book!.Find("2") is { Kind: MapSolveKind.Altar, Note: "转两下" }, "法 按点位找解法对得上");
        check(book.Find("1")!.Title == MapSolveKinds.ToChinese(MapSolveKind.Challenge), "法 标题为空时补类型中文名");
        check(book.Find("3")!.Steps[0].Label == "1", "法 站点序号缺省按顺序补");
        check(book.Find("") is null && book.Find("缺少") is null && book.Find(null) is null, "法 找不到点位时返回空");
    }

    private static void FailurePaths(Action<bool, string> check)
    {
        check(!MapSolveBook.TryParseJson("", out _, out var empty) && empty.Contains("空的", StringComparison.Ordinal), "法 空文本拒绝");
        check(!MapSolveBook.TryParseJson("{", out _, out var broken) && broken.Contains("JSON", StringComparison.Ordinal), "法 坏 JSON 拒绝");
        check(!MapSolveBook.TryParseJson("[1]", out _, out var notObject) && notObject.Contains("根", StringComparison.Ordinal), "法 根不是对象拒绝");
        check(!MapSolveBook.TryParseJson("{\"mapId\":\"900\",\"solves\":[]}", out _, out var noSchema) &&
              noSchema.Contains("版本号", StringComparison.Ordinal), "法 缺版本号拒绝");
        check(!MapSolveBook.TryParseJson("{\"schema\":9,\"mapId\":\"900\",\"solves\":[]}", out _, out var tooNew) &&
              tooNew.Contains("太新", StringComparison.Ordinal), "法 版本太新拒绝");
        check(!MapSolveBook.TryParseJson("{\"schema\":1,\"solves\":[]}", out _, out var noMap) &&
              noMap.Contains("地图编号", StringComparison.Ordinal), "法 缺地图编号拒绝");
        check(!MapSolveBook.TryParseJson("{\"schema\":1,\"mapId\":\"900\"}", out _, out var noList) &&
              noList.Contains("解法列表", StringComparison.Ordinal), "法 缺解法列表拒绝");
        check(!MapSolveBook.TryParseJson("{\"schema\":1,\"mapId\":\"900\",\"solves\":[]}", out _, out var none) &&
              none.Contains("一条解法都没有", StringComparison.Ordinal), "法 空解法列表拒绝");
        check(!MapSolveBook.TryParseJson("{\"schema\":1,\"mapId\":\"900\",\"solves\":[{\"pointId\":\"1\",\"kind\":\"puzzle\",\"grid\":{\"rows\":[\"S\"]}}]}", out _, out var kind) &&
              kind.Contains("类型", StringComparison.Ordinal), "法 未知解法类型拒绝");
        check(!MapSolveBook.TryParseJson("{\"schema\":1,\"mapId\":\"900\",\"solves\":[{\"pointId\":\"1\",\"kind\":\"altar\"}]}", out _, out var noGrid) &&
              noGrid.Contains("方格图", StringComparison.Ordinal), "法 缺方格图拒绝");
        check(!MapSolveBook.TryParseJson("{\"schema\":1,\"mapId\":\"900\",\"solves\":[{\"pointId\":\"1\",\"kind\":\"altar\",\"grid\":{\"rows\":[\"P\"]},\"steps\":[{\"col\":3,\"row\":0}]}]}", out _, out var outside) &&
              outside.Contains("超出", StringComparison.Ordinal), "法 站点越界拒绝");
        check(!MapSolveBook.TryParseJson("{\"schema\":1,\"mapId\":\"900\",\"solves\":[{\"pointId\":\"1\",\"kind\":\"altar\",\"grid\":{\"rows\":[\"P\"]}},{\"pointId\":\"1\",\"kind\":\"altar\",\"grid\":{\"rows\":[\"P\"]}}]}", out _, out var dup) &&
              dup.Contains("重复", StringComparison.Ordinal), "法 同一点位两条解法拒绝");
    }

    private static void FileRoundTrip(Action<bool, string> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "xingyuan-solve-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "900.json");
            File.WriteAllText(path, "{\"schema\":1,\"mapId\":\"900\",\"solves\":[{\"pointId\":\"1\",\"kind\":\"altar\",\"grid\":{\"rows\":[\"P\",\"S\"]}}]}", new UTF8Encoding(false));
            check(MapSolveBook.TryLoadFile(path, out var book, out var why), $"法 从磁盘读解法文件通过（{why}）");
            check(book is { Count: 1 } && book.Find("1") is not null, "法 读回来的解法能用");

            var missing = Path.Combine(dir, "999.json");
            check(!MapSolveBook.TryLoadFile(missing, out _, out var noFile) && noFile.Contains("找不到", StringComparison.Ordinal),
                "法 文件不存在时说找不到");
            check(!MapSolveBook.TryLoadFile(string.Empty, out _, out var noPath) && noPath.Length > 0, "法 没给路径时也说得出理由");
        }
        finally
        {
            try
            {
                Directory.Delete(dir, true);
            }
            catch (IOException)
            {
                // 清理失败不影响断言结论。
            }
        }
    }

    private static void SampleFile(Action<bool, string> check)
    {
        var path = FindRepoFile(Path.Combine("data", "map", "solves", "100.json"));
        check(path is not null, "法 示例解法文件在仓库里");
        if (path is null)
        {
            return;
        }

        var loaded = MapSolveBook.TryLoadFile(path, out var book, out var why);
        check(loaded, $"法 示例解法文件能读（{why}）");
        if (!loaded)
        {
            return;
        }

        check(book!.MapId == "100", "法 示例解法文件地图编号是 100");
        check(book.Count == 3, "法 示例解法文件有三条解法");
        check(book.Find("7816") is { Kind: MapSolveKind.Challenge }, "法 示例里有拍照点的探索挑战解法");
        check(book.Find("7812") is { Kind: MapSolveKind.Altar } altar && altar.Steps.Count == 4, "法 示例里有祭坛石柱四步顺序");
        check(book.Find("8147") is { Kind: MapSolveKind.Pushbox } pushbox && pushbox.Steps.Count == 3, "法 示例里有推箱三步顺序");

        foreach (var entry in book.Solves)
        {
            check(entry.Grid.Width >= 2 && entry.Grid.Height >= 2, $"法 解法「{entry.PointId}」的方格图不是一条线");
            check(entry.Note.Contains("示例", StringComparison.Ordinal), $"法 解法「{entry.PointId}」标了「示例，待实采」");
        }

        var text = File.ReadAllText(path, Encoding.UTF8);
        check(!text.Contains("\r\n", StringComparison.Ordinal), "法 示例解法文件是 LF 换行");
        check(text.StartsWith("{\n", StringComparison.Ordinal), "法 示例解法文件是缩进两格的 JSON");
        check(!text.Contains("\\u", StringComparison.Ordinal), "法 示例解法文件中文没被转义");
    }

    private static string? FindRepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        return null;
    }
}
