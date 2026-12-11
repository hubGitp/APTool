using System.Diagnostics;
using XingYuan.Core.Gacha;
using XingYuan.Core.Hosting;
using XingYuan.Core.Logging;
using XingYuan.Core.Storage;

/// <summary>
/// 3-4 基准（<c>--p3-bench=p3-4</c>）。
/// <para>
/// 两条判据，都是「错了会让用户数据看起来是对的」那类：
/// 1. **同一导入重复 10 次，净数量与统计完全一致**——幂等键是批次 ID + 摘要，重复导入必须一分不多一分不少；
///    这里比的是整份统计（总条数、分布、区间端点、间隔中位数与均值、样本数、缺口数），不是只比总数。
/// 2. **10 万条下分页查询 P95 ≤ 300 ms**——历史页每翻一页都走这条路径，慢了就是界面卡住。
/// </para>
/// <para>
/// 全程只用 <c>%TEMP%</c> 下的临时根，finally 里删干净，不碰用户正式库。
/// </para>
/// </summary>
internal static class GachaBench
{
    private const int RepeatRounds = 10;
    private const int RepeatRecords = 205;
    private const int BigRows = 100_000;
    private const int PageSize = 500;
    private const int PageSamples = 40;
    private const double PageP95LimitMs = 300;

    internal static int Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "xingyuan-gacha-bench-" + Guid.NewGuid().ToString("N")[..8]);
        var previousRoot = AccountPaths.ProductRoot;
        Directory.CreateDirectory(root);
        var log = new AgentLog(Path.Combine(root, "logs"), "p3-4-bench", recentLimit: 100, toConsole: false);
        try
        {
            AccountPaths.UseProductRoot(Path.Combine(root, "product"));
            var scope = AccountPaths.Create("0123456789abcdef", "cn-1");
            var opened = BusinessStore.Open(scope, BusinessStoreKinds.History, log);
            if (opened.Store is not { } store)
            {
                Console.WriteLine($"P3 BENCH FAILED：历史库打不开（{opened.Refusal ?? "无原因"}）");
                return 1;
            }

            using (store)
            {
                HistoryLedger.EnsureSchema(store);
                return Measure(new HistoryLedger(store, log), scope);
            }
        }
        finally
        {
            AccountPaths.UseProductRoot(previousRoot);
            log.Dispose();
            TryDelete(root);
        }
    }

    private static int Measure(HistoryLedger ledger, AccountScope scope)
    {
        Console.WriteLine($"== P3 A 批 · 抽卡导入与统计基准（p3-4）：幂等 {RepeatRounds} 轮 + {BigRows} 条分页 ==");
        var failed = 0;

        // ① 幂等：同一批次 ID + 同一摘要重复提交，统计必须逐项相同。
        var repeated = BuildRecords(scope, RepeatRecords, startSourceId: 1_000, epoch: DateTimeOffset.UtcNow.AddDays(-30));
        var digest = HistoryStaging.DigestOf("bench-repeat");
        string? signature = null;
        var stable = 0;
        for (var round = 0; round < RepeatRounds; round++)
        {
            var outcome = ledger.Commit("bench-repeat", repeated, "json-v1", digest);
            if (outcome.Status == HistoryCommitStatus.Rejected)
            {
                Console.WriteLine($"  提交被拒（第 {round + 1} 轮）：{outcome.Reason ?? "无原因"}");
                failed++;
                continue;
            }

            var current = Signature(ledger.Summarize());
            if (signature is null) signature = current;
            if (current == signature) stable++;
            else
            {
                Console.WriteLine($"  第 {round + 1} 轮统计漂移：期望 {signature}，实际 {current}");
                failed++;
            }
        }

        Console.WriteLine($"幂等轮数={RepeatRounds} 每轮记录={RepeatRecords} 统计一致={stable} 不一致={failed}");

        // ② 10 万条分页：一次提交造好，再按跨度取 40 页量延迟。
        var big = BuildRecords(scope, BigRows, startSourceId: 10_000, epoch: DateTimeOffset.UtcNow.AddDays(-200));
        var bigDigest = HistoryStaging.DigestOf("bench-big");
        var insert = Stopwatch.StartNew();
        var bigOutcome = ledger.Commit("bench-big", big, "json-v1", bigDigest);
        insert.Stop();
        if (bigOutcome.Status == HistoryCommitStatus.Rejected)
        {
            Console.WriteLine($"  大库提交被拒：{bigOutcome.Reason ?? "无原因"}");
            Console.WriteLine("P3 BENCH FAILED");
            return 1;
        }

        var total = ledger.Summarize().Total;
        var samples = new List<double>(PageSamples);
        var worst = 0L;
        var rowsSeen = 0;
        for (var index = 0; index < PageSamples; index++)
        {
            // 均匀铺开到全表，避免只测第一页（第一页最热、最快，测它没有意义）。
            var offset = index * (BigRows - PageSize) / (PageSamples - 1);
            var watch = Stopwatch.StartNew();
            var page = ledger.Query(offset, PageSize);
            watch.Stop();
            samples.Add(watch.Elapsed.TotalMilliseconds);
            worst = Math.Max(worst, watch.ElapsedMilliseconds);
            rowsSeen += page.Rows.Count;
        }

        samples.Sort();
        var p95 = samples[(int)Math.Ceiling(0.95 * samples.Count) - 1];
        Console.WriteLine($"分页样本={PageSamples} 每页={PageSize} 命中行={rowsSeen} 总条数={total} "
                          + $"P95={p95:F1} ms 最慢={worst} ms 上限={PageP95LimitMs:F0} ms 建库耗时={insert.ElapsedMilliseconds} ms");

        if (p95 > PageP95LimitMs)
        {
            Console.WriteLine($"  分页 P95 超上限：{p95:F1} ms > {PageP95LimitMs:F0} ms");
            failed++;
        }

        if (total < BigRows + RepeatRecords)
        {
            Console.WriteLine($"  总条数偏少：{total} < {BigRows + RepeatRecords}（重复提交不该丢行，也不该多加行）");
            failed++;
        }

        if (failed != 0)
        {
            Console.WriteLine("P3 BENCH FAILED");
            return 1;
        }

        Console.WriteLine("P3 BENCH ALL PASSED");
        return 0;
    }

    /// <summary>造记录：账号与服区取自作用域，时间按秒递推，卡池/物品/稀有度轮流出现。</summary>
    private static List<GachaRecord> BuildRecords(AccountScope scope, int count, long startSourceId, DateTimeOffset epoch)
    {
        var pools = new[] { "standard", "limited", "weapon" };
        var items = new[] { "星尘", "潮汐之刃", "灰烬信标", "深海回响", "黎明残页" };
        var rarities = new[] { GachaRarity.R, GachaRarity.SR, GachaRarity.SSR };
        var records = new List<GachaRecord>(count);
        for (var index = 0; index < count; index++)
        {
            records.Add(new GachaRecord(
                startSourceId + index,
                scope.RegionId,
                pools[index % pools.Length],
                items[index % items.Length],
                rarities[index % rarities.Length],
                epoch.AddSeconds(index * 7L),
                480,
                GachaTimePrecision.Second,
                "json-v1",
                "json"));
        }

        return records;
    }

    /// <summary>统计签名：把整份汇总压成一行文本，方便左右比对与打出差异。</summary>
    private static string Signature(HistorySummary summary)
        => string.Join('|',
            summary.Total,
            Buckets(summary.Pools),
            Buckets(summary.Items),
            Buckets(summary.Rarities),
            summary.Earliest?.ToUnixTimeSeconds() ?? long.MinValue,
            summary.Latest?.ToUnixTimeSeconds() ?? long.MinValue,
            summary.MedianGapSeconds?.ToString("F3") ?? "null",
            summary.MeanGapSeconds?.ToString("F3") ?? "null",
            summary.IntervalSamples,
            summary.GapCount);

    private static string Buckets(IReadOnlyList<HistoryBucket> buckets)
        => string.Join(',', buckets.Select(bucket => $"{bucket.Key}={bucket.Count}"));

    /// <summary>删临时根：失败只留一行，不把基准判成失败（删不掉是环境问题，不是逻辑错）。</summary>
    private static void TryDelete(string root)
    {
        try
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"  warn 临时根未删除（{root}）：{ex.Message}");
        }
    }
}
