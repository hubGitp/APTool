using System.Text;
using XingYuan.Core.Gacha;

// 3-4「2A 解析与去重」金样：JSON v1 / CSV v1 两个口径、限额门禁、时区不猜、按身份去重合并。
// 只碰解析器与去重器（不经过 Worker / 数据库），临时文件全部落在
// %TEMP%\xingyuan-gacha-parse-<guid8>，用例结束在 finally 里删干净；绝不写用户正式数据目录，
// 也不复用 BusinessStoreFixtures（那套要开真库，跟这一组无关）。
internal static class GachaParseAssertions
{
    internal static void Run(Action<bool, string> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "xingyuan-gacha-parse-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            Case(check, "JSON v1 正常解析", () => JsonHappyPath(check, dir));
            Case(check, "CSV v1 正常解析", () => CsvHappyPath(check, dir));
            Case(check, "CSV 带 BOM + CRLF + 引号内含逗号/换行/双引号转义", () => CsvRfc4180(check, dir));
            Case(check, "JSON 与 CSV 同义输入解析出同一批记录", () => JsonCsvAgree(check, dir));
            Case(check, "ParseAuto 按首字符判形", () => Auto(check, dir));
            Case(check, "缺时区不猜", () => MissingTimezone(check));
            Case(check, "非法稀有度与坏时间", () => BadFields(check));
            Case(check, "空文本 / 超长 / 行数 / 深度 / schema 门禁", () => WholeFileRejections(check));
            Case(check, "同一秒多条合法", () => SameSecond(check));
            Case(check, "去重合并（跨档案 / 重复 / 冲突 / 缺编号）", () => Dedupe(check));
        }
        finally
        {
            Cleanup(dir, check);
        }
    }

    // ── 各用例 ──────────────────────────────────────────────────────────────

    private static void JsonHappyPath(Action<bool, string> check, string dir)
    {
        const string json = """
            {"schema":"xingyuan.gacha/1","items":[{"id":"123","pool":"standard","item":"星尘","rarity":3,"at":"2026-12-11T08:00:00+08:00"}]}
            """;
        var path = Write(dir, "happy.json", json);
        var result = GachaParser.ParseJson(Read(path), "cn-1");

        check(result.Ok && result.FatalReason is null, "JSON 正常解析：整体成功、无致命原因");
        check(result.Items.Count == 1 && result.Accepted == 1 && result.Rejected == 0, "JSON 正常解析：1 条可用、0 条被拒");
        var record = result.Items[0].Record;
        check(
            record is { SourceId: 123, PoolId: "standard", ItemName: "星尘", Rarity: GachaRarity.R },
            "JSON 正常解析：编号 123 / 卡池 standard / 物品 星尘 / 稀有度 R");
        check(
            record is not null && record.OccurredAt == new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.Zero),
            "JSON 正常解析：+08:00 的 08:00 归一到 UTC 00:00");
        check(
            record is not null && record.OccurredAt.Offset == TimeSpan.Zero && record.OriginalOffsetMinutes == 480,
            "JSON 正常解析：OccurredAt 偏移为 0，原始偏移另存 480 分钟");
        check(
            record is not null
                && record.Precision == GachaTimePrecision.Second
                && record.RegionId == "cn-1"
                && record.SourceNamespace == "json-v1"
                && record.SourceFormat == "json",
            "JSON 正常解析：秒精度 / 服区 / 命名空间 json-v1 / 来源格式 json");
    }

    private static void CsvHappyPath(Action<bool, string> check, string dir)
    {
        const string csv = "id,pool,item,rarity,at\n7,target,星轨,5,2026-12-11T20:30:15Z\n";
        var path = Write(dir, "happy.csv", csv);
        var result = GachaParser.ParseCsv(Read(path), "cn-1");

        check(result.Ok && result.Accepted == 1 && result.Rejected == 0, "CSV 正常解析：整体成功且 1 条可用");
        var record = result.Items[0].Record;
        check(
            record is { SourceId: 7, PoolId: "target", ItemName: "星轨", Rarity: GachaRarity.SSR, OriginalOffsetMinutes: 0 },
            "CSV 正常解析：编号 7 / 卡池 target / 物品 星轨 / SSR / 偏移 0");
        check(
            record is not null
                && record.OccurredAt == new DateTimeOffset(2026, 12, 11, 20, 30, 15, TimeSpan.Zero)
                && record.Precision == GachaTimePrecision.Second,
            "CSV 正常解析：Z 时间原样进 UTC 且为秒精度");
        check(record is not null && record.SourceNamespace == "csv-v1", "CSV 正常解析：命名空间 csv-v1");
    }

    private static void CsvRfc4180(Action<bool, string> check, string dir)
    {
        // 表头大小写混写、列顺序打乱（at 提到最前），id 仍要认得；行尾 CRLF，
        // 引号内既有逗号又有换行，还有 "" 转义。
        var csv = string.Concat(
            "at,ID,item,RARITY,Pool\r\n",
            "2026-12-11T08:00:00+08:00,1,\"星尘,限定\",5,standard\r\n",
            "2026-12-11T09:00:00+08:00,2,\"两行\n星尘\",4,standard\r\n",
            "2026-12-11T10:00:00+08:00,3,\"他说\"\"抽到了\"\"\",3,standard\r\n");
        var path = Write(dir, "quoted.csv", csv, bom: true);
        // 用 ReadAllBytes 自己解码，保留 BOM：File.ReadAllText 会把 BOM 吃掉，就测不到解析器的容错。
        var result = GachaParser.ParseCsv(ReadKeepingBom(path), "cn-1");

        check(result.Ok && result.Accepted == 3 && result.Rejected == 0, "CSV 带 BOM/CRLF：3 条全部可用");
        check(
            result.Items.Select(item => item.Record?.SourceId).SequenceEqual([1L, 2L, 3L]),
            "CSV 带 BOM/CRLF：表头大小写不敏感、列顺序不同仍能认出 id 列");
        check(
            result.Items[0].Record?.ItemName == "星尘,限定",
            "CSV 引号内逗号：物品名解析为「星尘,限定」而不是拆成两列");
        check(
            result.Items[1].Record?.ItemName == "两行\n星尘",
            "CSV 引号内换行：物品名保留中间那一个 LF");
        check(
            result.Items[2].Record?.ItemName == "他说\"抽到了\"",
            "CSV 双引号转义：\"\" 还原成一个引号");
        check(
            result.Items.All(item => item.Record?.OriginalOffsetMinutes == 480),
            "CSV 带 BOM/CRLF：三行的原始偏移都是 +08:00");
    }

    private static void JsonCsvAgree(Action<bool, string> check, string dir)
    {
        const string json = """
            {"schema":"xingyuan.gacha/1","items":[
              {"id":"11","pool":"standard","item":"星尘","rarity":3,"at":"2026-12-11T08:00:00+08:00"},
              {"id":"12","pool":"standard","item":"星轨","rarity":5,"at":"2026-12-11T09:30Z"}]}
            """;
        const string csv = "id,pool,item,rarity,at\n11,standard,星尘,3,2026-12-11T08:00:00+08:00\n12,standard,星轨,5,2026-12-11T09:30Z\n";

        var fromJson = GachaParser.ParseJson(Read(Write(dir, "agree.json", json)), "cn-1");
        var fromCsv = GachaParser.ParseCsv(Read(Write(dir, "agree.csv", csv)), "cn-1");

        check(fromJson.Accepted == 2 && fromCsv.Accepted == 2, "JSON/CSV 同义输入：两边都接受 2 条");
        check(
            fromJson.Items.Select(item => item.Record).SequenceEqual(fromCsv.Items.Select(item => item.Record), RecordComparer.Instance),
            "JSON/CSV 同义输入：逐字段比较记录集合完全相同（时间/偏移/精度/编号/卡池/物品/稀有度）");
    }

    private static void MissingTimezone(Action<bool, string> check)
    {
        const string json = """
            {"schema":"xingyuan.gacha/1","items":[
              {"id":"21","pool":"standard","item":"星尘","rarity":3,"at":"2026-12-11T08:00:00"}]}
            """;
        var fromJson = GachaParser.ParseJson(json, "cn-1");
        check(fromJson.Ok && fromJson.Accepted == 0 && fromJson.Rejected == 1, "缺时区（JSON）：整体成功但这一条被拒");
        check(fromJson.Items[0].Reason == "timezone-missing", "缺时区（JSON）：原因是 timezone-missing");
        check(fromJson.Items[0].Record is null, "缺时区（JSON）：不猜本机时区，记录为空");

        const string csv = "id,pool,item,rarity,at\n22,standard,星尘,3,2026-12-11 08:00\n";
        var fromCsv = GachaParser.ParseCsv(csv, "cn-1");
        check(fromCsv.Items.Count == 1 && fromCsv.Items[0].Reason == "timezone-missing", "缺时区（CSV）：原因是 timezone-missing");
        check(fromCsv.Items[0].Record is null, "缺时区（CSV）：记录为空，绝不按本机时区凑时间");
    }

    private static void BadFields(Action<bool, string> check)
    {
        const string json = """
            {"schema":"xingyuan.gacha/1","items":[
              {"id":"41","pool":"standard","item":"星尘","rarity":6,"at":"2026-12-11T08:00:00+08:00"},
              {"id":"42","pool":"standard","item":"星尘","at":"2026-12-11T08:00:00+08:00"},
              {"id":"43","pool":"standard","item":"星尘","rarity":3,"at":"2026-13-45T08:00:00+08:00"}]}
            """;
        var result = GachaParser.ParseJson(json, "cn-1");

        check(result.Accepted == 0 && result.Rejected == 3, "非法字段：三条全被拒");
        check(result.Items[0].Reason == "parse-bad-rarity", "非法稀有度：原因是 parse-bad-rarity");
        check(
            result.Items[0].Record is { Rarity: GachaRarity.Unknown },
            "非法稀有度：记录仍带出（稀有度记 Unknown）以便预览原始行");
        check(result.Items[1].Reason == "parse-missing-field:rarity", "缺稀有度列：原因是 parse-missing-field:rarity");
        check(result.Items[2].Reason == "parse-bad-time" && result.Items[2].Record is null, "坏时间：原因是 parse-bad-time 且记录为空");

        const string csv = "id,pool,item,rarity,at\n44,standard,星尘,四星,2026-12-11T08:00:00+08:00\n";
        var fromCsv = GachaParser.ParseCsv(csv, "cn-1");
        check(fromCsv.Items[0].Reason == "parse-bad-rarity", "非法稀有度（CSV）：原因是 parse-bad-rarity");

        const string missingAtCell = "id,pool,item,rarity,at\n45,standard,星尘,3\n";
        var missingCell = GachaParser.ParseCsv(missingAtCell, "cn-1");
        check(missingCell.Items[0].Reason == "parse-missing-field:at", "CSV 行字段比表头少：缺的按 parse-missing-field:at 拒");
    }

    private static void WholeFileRejections(Action<bool, string> check)
    {
        var emptyJson = GachaParser.ParseJson(string.Empty, "cn-1");
        check(!emptyJson.Ok && emptyJson.FatalReason == "parse-empty" && emptyJson.Items.Count == 0, "空文本（JSON）：parse-empty 且逐条结论为空");

        var blankCsv = GachaParser.ParseCsv("  \r\n\t\r\n", "cn-1");
        check(blankCsv.FatalReason == "parse-empty", "全空白（CSV）：parse-empty");

        // 超长按 UTF-8 字节数算：一个汉字三字节，所以字符数是限额的三分之一再多两个。
        var tooLarge = GachaParser.ParseJson(new string('中', (GachaLimits.MaxTextBytes / 3) + 2), "cn-1");
        check(tooLarge.FatalReason == "parse-too-large", "超长文本：parse-too-large（按 UTF-8 字节数，不是字符数）");

        var tooManyRows = GachaParser.ParseCsv(ManyRowsCsv(GachaLimits.MaxRows + 1), "cn-1");
        check(tooManyRows.FatalReason == "parse-too-many-rows", "行数超限：parse-too-many-rows");

        var tooDeep = GachaParser.ParseJson(DeepJson(GachaLimits.MaxJsonDepth), "cn-1");
        check(tooDeep.FatalReason == "parse-json-depth", "JSON 深度超限：parse-json-depth");

        const string wrongSchema = """{"schema":"xingyuan.gacha/2","items":[]}""";
        check(GachaParser.ParseJson(wrongSchema, "cn-1").FatalReason == "parse-unsupported-version", "schema 不是 v1：parse-unsupported-version");

        const string noItems = """{"schema":"xingyuan.gacha/1"}""";
        check(GachaParser.ParseJson(noItems, "cn-1").FatalReason == "parse-missing-field:items", "缺 items：parse-missing-field:items");

        const string brokenJson = """{"schema":"xingyuan.gacha/1","items":[}""";
        check(GachaParser.ParseJson(brokenJson, "cn-1").FatalReason == "parse-json-invalid", "JSON 语法错：parse-json-invalid");

        const string noAtColumn = "id,pool,item,rarity\n1,standard,星尘,3\n";
        check(GachaParser.ParseCsv(noAtColumn, "cn-1").FatalReason == "parse-missing-field:at", "CSV 表头缺列：parse-missing-field:at");

        // 表头齐、数据行全空：不算空文件，只是没有可用行。
        var headerOnly = GachaParser.ParseCsv("id,pool,item,rarity,at\n", "cn-1");
        check(headerOnly.FatalReason == "parse-empty", "只有表头没有数据行：整体 parse-empty");
    }

    private static void SameSecond(Action<bool, string> check)
    {
        const string json = """
            {"schema":"xingyuan.gacha/1","items":[
              {"id":"31","pool":"standard","item":"星尘","rarity":3,"at":"2026-12-11T08:00:00+08:00"},
              {"id":"32","pool":"standard","item":"星尘","rarity":3,"at":"2026-12-11T08:00:00+08:00"}]}
            """;
        var result = GachaParser.ParseJson(json, "cn-1");
        check(result.Accepted == 2 && result.Rejected == 0, "同一秒两条：全部接受，不误判重复");

        var first = result.Items[0].Record!;
        var second = result.Items[1].Record!;
        var merged = GachaDedupe.Merge("acc-A", [first], [second]);
        check(
            merged.NewCount == 1 && merged.DuplicateCount == 0 && merged.ConflictCount == 0,
            "同一秒两条：编号不同即身份不同，合并后是 1 条新增、0 重复、0 冲突");
    }

    private static void Auto(Action<bool, string> check, string dir)
    {
        // 前置 BOM + 空白：判形要跳过它们再决定按哪种口径。
        const string json = "\uFEFF  \n{\"schema\":\"xingyuan.gacha/1\",\"items\":[{\"id\":\"51\",\"pool\":\"p\",\"item\":\"星尘\",\"rarity\":4,\"at\":\"2026-12-11T08:00:00+08:00\"}]}";
        var fromJson = GachaParser.ParseAuto(json, "cn-1");
        check(fromJson.Ok && fromJson.Accepted == 1, "ParseAuto：BOM + 空白后的首字符 { 按 JSON 解析");
        check(fromJson.Items[0].Record?.SourceNamespace == "json-v1", "ParseAuto：JSON 侧命名空间是 json-v1");

        var fromCsv = GachaParser.ParseAuto(Read(Write(dir, "auto.csv", "id,pool,item,rarity,at\n52,p,星尘,4,2026-12-11T08:00:00+08:00\n")), "cn-1");
        check(
            fromCsv.Ok && fromCsv.Accepted == 1 && fromCsv.Items[0].Record?.SourceNamespace == "csv-v1",
            "ParseAuto：非 { / [ 开头按 CSV 解析，命名空间 csv-v1");
    }

    private static void Dedupe(Action<bool, string> check)
    {
        var record = MakeRecord(61, "星尘");
        check(
            GachaDedupe.IdentityKey("acc-A", record) is { } keyA && GachaDedupe.IdentityKey("acc-B", record) is { } keyB && keyA != keyB,
            "跨档案同编号：IdentityKey 不同，两个档案的记录不会互相判重");
        check(
            GachaDedupe.IdentityKey("acc-A", record with { RegionId = "jp-1" }) != GachaDedupe.IdentityKey("acc-A", record),
            "跨服区同编号：IdentityKey 不同");
        check(GachaDedupe.IdentityKey("acc-A", record)!.Contains("61", StringComparison.Ordinal), "身份键里带着来源编号");

        var duplicate = GachaDedupe.Merge("acc-A", [record], [record]);
        check(
            duplicate.DuplicateCount == 1 && duplicate.NewCount == 0 && duplicate.ConflictCount == 0,
            "同身份同字段：判 Duplicate");
        check(duplicate.Entries[0].Reason is null, "同身份同字段：Duplicate 不带原因");

        var conflict = GachaDedupe.Merge("acc-A", [record], [record with { ItemName = "星轨" }]);
        check(conflict.ConflictCount == 1 && conflict.NewCount == 0, "同身份不同字段：判 Conflict，不入库也不新增");
        check(conflict.Entries[0].Reason == "duplicate-conflict", "同身份不同字段：原因 duplicate-conflict");
        check(conflict.Entries[0].Record.ItemName == "星轨", "同身份不同字段：返回的是新来那条证据，旧记录不被覆盖");

        var noId = GachaDedupe.Merge("acc-A", [record], [record with { SourceId = null }]);
        check(noId.NewCount == 1 && noId.Entries[0].Kind == GachaMergeKind.New, "缺编号：照样算 New");
        check(noId.Entries[0].Reason == "identity-ambiguous", "缺编号：原因 identity-ambiguous（需人工核对）");
        check(GachaDedupe.IdentityKey("acc-A", record with { SourceId = null }) is null, "缺编号：IdentityKey 为空");

        var inBatch = GachaDedupe.Merge("acc-A", [], [record, record]);
        check(
            inBatch.NewCount == 1 && inBatch.DuplicateCount == 1,
            "同一批内同编号：第二条判 Duplicate，一次导入写不进重复行");

        // 换档案就是另一个身份：acc-B 的库里没有这条，所以是 New 而不是重复。
        var otherAccount = GachaDedupe.Merge("acc-B", [], [record]);
        check(
            otherAccount.NewCount == 1 && otherAccount.DuplicateCount == 0,
            "跨档案同编号：另一个档案的库里没有这条，判 New 而不是重复");
    }

    // ── 小工具 ──────────────────────────────────────────────────────────────

    /// <summary>跑一个用例；用例自己炸了也要计为失败，不能让异常变成「0 失败」或吞掉后面的用例。</summary>
    private static void Case(Action<bool, string> check, string name, Action body)
    {
        try
        {
            body();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            check(false, $"{name}（用例自身异常：{ex.GetType().Name} {ex.Message}）");
        }
    }

    private static string Write(string dir, string name, string content, bool bom = false)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, content, new UTF8Encoding(bom));
        return path;
    }

    private static string Read(string path) => File.ReadAllText(path, Encoding.UTF8);

    /// <summary>读字节再自己解码，保留 BOM（File.ReadAllText 会吃掉 BOM，就测不到解析器的容错）。</summary>
    private static string ReadKeepingBom(string path) => new UTF8Encoding(false).GetString(File.ReadAllBytes(path));

    private static void Cleanup(string dir, Action<bool, string> check)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            check(!Directory.Exists(dir), "临时目录用完即删（%TEMP%\\xingyuan-gacha-parse-* 不留残留）");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 删不掉不算功能失败，但要让信号可见；目录在 %TEMP% 下，系统会清。
            check(false, $"临时目录清理失败（{dir}）：{ex.Message}");
        }
    }

    private static GachaRecord MakeRecord(long? id, string item)
        => new(
            id,
            "cn-1",
            "standard",
            item,
            GachaRarity.SSR,
            new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.FromHours(8)).ToUniversalTime(),
            480,
            GachaTimePrecision.Second,
            "json-v1",
            "json");

    private static string ManyRowsCsv(int dataRows)
    {
        var builder = new StringBuilder("id,pool,item,rarity,at\n", 64 + (dataRows * 48));
        for (var i = 1; i <= dataRows; i++) builder.Append("1,standard,星尘,3,2026-12-11T08:00:00+08:00\n");
        return builder.ToString();
    }

    /// <summary>items[0] 挂一串纯嵌套数组：总深度由这串括号决定（root 1 + items 2 + 对象 3 + depth）。</summary>
    private static string DeepJson(int depth)
        => "{\"schema\":\"xingyuan.gacha/1\",\"items\":[{\"id\":\"1\",\"pool\":\"p\",\"item\":\"i\",\"rarity\":3,"
            + "\"at\":\"2026-12-11T08:00:00+08:00\",\"probe\":"
            + new string('[', depth)
            + new string(']', depth)
            + "}]}";

    /// <summary>记录逐字段比较（含可空编号；跳过 <c>string</c> 之外没有可比性的引用）。</summary>
    private sealed class RecordComparer : IEqualityComparer<GachaRecord?>
    {
        internal static readonly RecordComparer Instance = new();

        public bool Equals(GachaRecord? left, GachaRecord? right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left is null || right is null) return false;
            return left.SourceId == right.SourceId
                && left.RegionId == right.RegionId
                && left.PoolId == right.PoolId
                && left.ItemName == right.ItemName
                && left.Rarity == right.Rarity
                && left.OccurredAt.UtcDateTime == right.OccurredAt.UtcDateTime
                && left.OriginalOffsetMinutes == right.OriginalOffsetMinutes
                && left.Precision == right.Precision;
        }

        public int GetHashCode(GachaRecord? obj) => obj is null ? 0 : HashCode.Combine(obj.SourceId, obj.ItemName, obj.OccurredAt.UtcDateTime);
    }
}
