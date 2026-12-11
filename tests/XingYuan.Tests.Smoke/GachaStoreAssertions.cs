using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using XingYuan.Core.Gacha;
using XingYuan.Core.Hosting;
using XingYuan.Core.Logging;
using XingYuan.Core.Storage;

// 3-4「2B Worker 历史库与分块暂存提交」+「2D OCR 适配」金样。
// 只碰 Core（业务库组件、HistoryLedger/HistoryStaging、GachaOcr），不经过 Worker 客户端：
// 断言的就是发布出去的那一份代码。全部用例跑 %TEMP%\xingyuan-gacha-store-<guid8>，
// 进出成对恢复 AccountPaths 的产品根，绝不写用户正式数据目录。

internal static class GachaStoreAssertions
{
    internal static void Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "xingyuan-gacha-store-" + Guid.NewGuid().ToString("N")[..8]);
        var previousRoot = AccountPaths.ProductRoot;
        Directory.CreateDirectory(root);
        // 日志句柄必须在删目录之前关掉：Windows 上还有打开的文件时 Delete 会失败，临时目录就留下来了。
        var log = new AgentLog(Path.Combine(root, "logs"), "p3-4", recentLimit: 200, toConsole: false);
        try
        {
            AccountPaths.UseProductRoot(Path.Combine(root, "product"));
            CommitAndStats(check, root, log);
            Isolation(check, log);
            Staging(check, root, log);
            Ocr(check, root);
        }
        finally
        {
            AccountPaths.UseProductRoot(previousRoot);
            log.Dispose();
            TryDelete(root);
        }
    }

    /// <summary>①分块提交成功 / ②同 ID 同摘要幂等 / ③同 ID 异摘要拒绝 / ④撤销 / 统计与分页。</summary>
    private static void CommitAndStats(Action<bool, string> check, string root, AgentLog log)
    {
        var scope = AccountPaths.Create("0123456789abcdef", "cn-1");
        var opened = BusinessStore.Open(scope, BusinessStoreKinds.History, log);
        if (opened.Store is not { } store)
        {
            check(false, $"①历史库打开成功（被拒：{opened.Refusal ?? "无原因"}）");
            return;
        }

        using (store)
        {
            check(opened.Refusal is null && !store.ReadOnly, "①历史库按作用域打开、可写");
            check(HistoryLedger.EnsureSchema(store), "①首次打开建出 history_batches / history_records");
            check(HistorySchema.Version == 1, "①历史库 schema 版本为 1");
            check(!HistoryLedger.EnsureSchema(store), "①建表幂等（第二次不再写 DDL）");

            var ledger = new HistoryLedger(store, log);
            var payload = Payload(
                ("1001", "standard", "星尘", 3, "2026-12-11T08:00:00+08:00"),
                ("1002", "standard", "晨曦之剑", 5, "2026-12-11T08:05:00+08:00"));
            var cut = payload.Length / 2;
            var declaration = new HistoryStageDeclaration(scope, 1, 2, HistoryStaging.DigestOf(payload), "json-v1");
            var clock = new ManualClock(new DateTimeOffset(2026, 12, 11, 0, 10, 0, TimeSpan.Zero));
            var staging = new HistoryStaging(scope, Path.Combine(root, "stage-a"), TimeSpan.FromMinutes(10), () => clock.Now, log);

            check(staging.Stage("batch-0001", 0, payload[..cut], declaration).Ok, "①第 1 块暂存成功");
            check(staging.Stage("batch-0001", 1, payload[cut..]).Ok, "①第 2 块暂存成功（后续块可省略令牌）");
            check(staging.OpenBatchId == "batch-0001", "①写入会话绑定到该批次");
            var committed = staging.Commit(batch => ledger.Commit(batch));
            check(
                committed is { Status: HistoryCommitStatus.Committed, Written: 2, Skipped: 0, Reason: null },
                $"①末块核对后一事务发布 2 条（实际 {committed.Status}/{committed.Written}）");
            check(!Directory.Exists(Path.Combine(root, "stage-a", "batch-0001")), "①提交成功后暂存目录已清掉");

            var page = ledger.Query(0, 10);
            check(page.Total == 2 && page.Rows.Count == 2, "①分页查询查到 2 条");
            check(
                page.Rows[0] is { PoolId: "standard", ItemName: "晨曦之剑", Rarity: GachaRarity.SSR }
                    && page.Rows[0].OccurredAt.Offset == TimeSpan.Zero
                    && page.Rows[0].OffsetMinutes == 480,
                "①记录按 UTC 落库，原始偏移另存");
            check(page.Rows.All(row => row.IdentityKey is not null && row.SourceNamespace == "json-v1"), "①身份键与来源命名空间落库");

            var summary = ledger.Summarize();
            check(summary.Total == 2, "①统计样本数 2");
            check(summary.Pools is [{ Key: "standard", Count: 2 }], "①卡池分布 standard×2");
            check(summary.Rarities.Any(bucket => bucket.Key == "5" && bucket.Count == 1), "①稀有度分布含 5 星 1 次");
            check(
                summary.GapCount == 0 && summary.MedianGapSeconds is { } median && Math.Abs(median - 300) < 0.001,
                "①间隔中位数 300 秒、无缺口");
            check(summary.Earliest is not null && summary.Latest is not null, "①覆盖区间非空");

            // ②同批次同摘要重跑＝幂等命中，不重复写。
            check(staging.Stage("batch-0001", 0, payload[..cut], declaration).Ok, "②重跑时第 1 块重新暂存成功");
            check(staging.Stage("batch-0001", 1, payload[cut..]).Ok, "②重跑时第 2 块重新暂存成功");
            var replay = staging.Commit(batch => ledger.Commit(batch));
            check(replay.Status == HistoryCommitStatus.Duplicate, "②同批次同摘要重跑＝幂等命中（Duplicate）");
            check(ledger.Query(0, 10).Total == 2, "②幂等命中不重复写（仍 2 条）");

            // ③同批次异摘要＝拒绝，且不改动已有数据。
            var other = Payload(("2001", "standard", "残响", 4, "2026-12-12T08:00:00+08:00"));
            var conflictDeclaration = declaration with
            {
                ExpectedCount = 1,
                ExpectedDigest = HistoryStaging.DigestOf(other),
            };
            check(staging.Stage("batch-0001", 0, other, conflictDeclaration).Ok, "③换内容的同批次可以暂存（核对在末块做）");
            var conflict = staging.Commit(batch => ledger.Commit(batch));
            check(
                conflict is { Status: HistoryCommitStatus.Rejected, Reason: "history-batch-conflict" },
                $"③同批次异摘要被拒（history-batch-conflict，实际 {conflict.Reason}）");
            check(ledger.Query(0, 10).Total == 2, "③冲突不写任何行");

            // ④撤销：只标记批次，统计不再计入，行还在。
            check(ledger.Revoke("batch-0001", out var revokeReason) && revokeReason is null, "④撤销批次成功");
            check(ledger.Summarize().Total == 0 && ledger.Query(0, 10).Total == 0, "④撤销后统计与查询都不再计入该批");
            check(
                ledger.Query(0, 10, new HistoryFilter { IncludeRevoked = true }).Total == 2,
                "④撤销不物理删行（诊断视图仍看得到）");
            check(ledger.Revoke("batch-0001", out _), "④重复撤销同一批幂等");
            check(
                !ledger.Revoke("batch-0001-missing", out var missingReason) && missingReason == "history-batch-missing",
                "④撤销不存在的批次给 history-batch-missing");
        }
    }

    /// <summary>⑤跨档案（两个账号根）与跨服区互不可见。</summary>
    private static void Isolation(Action<bool, string> check, AgentLog log)
    {
        var accountA = AccountPaths.NewAccountId();
        var accountB = AccountPaths.NewAccountId();
        var aAsia = AccountPaths.Create(accountA, "cn-1");
        var aEurope = AccountPaths.Create(accountA, "eu-1");
        var bAsia = AccountPaths.Create(accountB, "cn-1");

        var (store, ledger) = Open(aAsia, log);
        if (store is null || ledger is null)
        {
            check(false, "⑤跨档案用例的历史库打开成功");
            return;
        }

        using (store)
        {
            var commit = ledger.Commit("batch-a", OneRecord(scope: aAsia, sourceId: 9001), "json-v1", HistoryStaging.DigestOf("batch-a"));
            check(commit.Status == HistoryCommitStatus.Committed && commit.Written == 1, "⑤档案 A 的 cn-1 写入 1 条");

            var (europeStore, europeLedger) = Open(aEurope, log);
            var (otherStore, otherLedger) = Open(bAsia, log);
            try
            {
                check(europeLedger?.Query(0, 10).Total == 0, "⑤同档案不同服区看不到别的服区的记录");
                check(otherLedger?.Query(0, 10).Total == 0, "⑤另一个档案看不到本档案的记录");
                check(
                    !string.Equals(
                        AccountPaths.DatabasePath(aAsia, BusinessStoreKinds.History),
                        AccountPaths.DatabasePath(aEurope, BusinessStoreKinds.History),
                        StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(
                        AccountPaths.Root(aAsia), AccountPaths.Root(bAsia), StringComparison.OrdinalIgnoreCase),
                    "⑤历史库文件按档案根 + 服区目录隔离");
            }
            finally
            {
                europeStore?.Dispose();
                otherStore?.Dispose();
            }
        }
    }

    /// <summary>⑥暂存超时 / ⑦块超限 / ⑧条数不符与摘要不符 / ⑨孤儿回收。</summary>
    private static void Staging(Action<bool, string> check, string root, AgentLog log)
    {
        var scope = AccountPaths.Create(AccountPaths.DefaultAccountId, "stage-cn");
        var stageRoot = Path.Combine(root, "stage-c");
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.Zero));
        var staging = new HistoryStaging(scope, stageRoot, TimeSpan.FromSeconds(5), () => clock.Now, log);
        var payload = Payload(("3001", "standard", "星尘", 3, "2026-12-11T08:00:00+08:00"));
        var declaration = new HistoryStageDeclaration(scope, 7, 1, HistoryStaging.DigestOf(payload), "json-v1");

        check(staging.Stage("batch-timeout", 0, payload, declaration).Ok, "⑥首块暂存成功");
        clock.Advance(TimeSpan.FromMinutes(10));
        var expired = staging.Stage("batch-timeout", 1, payload);
        check(
            expired is { Ok: false, Reason: "history-stage-timeout" },
            $"⑥超过保留期再收块＝history-stage-timeout（实际 {expired.Reason}）");
        check(!Directory.Exists(Path.Combine(stageRoot, "batch-timeout")), "⑥超时的暂存已从磁盘清掉");

        var huge = new string('x', HistoryStaging.MaxChunkBytes + 1);
        var tooLarge = staging.Stage("batch-large", 0, huge, declaration);
        check(
            tooLarge is { Ok: false, Reason: "history-stage-too-large" },
            $"⑦单块超过 512 KiB 被拒（history-stage-too-large，实际 {tooLarge.Reason}）");

        check(staging.Stage("batch-scope", 0, payload, declaration).Ok, "⑥会话打开成功");
        var stale = staging.Stage("batch-scope", 1, payload, declaration with { Generation = 8 });
        check(
            stale is { Ok: false, Reason: "history-stage-scope-mismatch" },
            $"⑥令牌代次不一致被拒（history-stage-scope-mismatch，实际 {stale.Reason}）");
        var switched = staging.Stage("batch-other", 0, payload, declaration);
        check(
            switched is { Ok: false, Reason: "history-stage-session-closed" },
            $"⑥同一会话里换批次被拒（history-stage-session-closed，实际 {switched.Reason}）");
        check(staging.Abort("test") == 1, "⑥Abort 丢掉未提交暂存");

        // 摘要不符：不发布，且不调用 publish。
        check(staging.Stage("batch-digest", 0, payload, declaration with { ExpectedDigest = new string('0', 64) }).Ok, "⑧摘要不符的批次先暂存");
        var digestMismatch = staging.Commit(_ => HistoryCommitOutcome.Reject("should-not-publish"));
        check(
            digestMismatch is { Status: HistoryCommitStatus.Rejected, Reason: "history-commit-digest-mismatch" },
            $"⑧摘要不符＝history-commit-digest-mismatch（实际 {digestMismatch.Reason}）");

        // 条数不符：声明 2 条、实收 1 条。
        check(staging.Stage("batch-count", 0, payload, declaration with { ExpectedCount = 2 }).Ok, "⑧条数不符的批次先暂存");
        var countMismatch = staging.Commit(_ => HistoryCommitOutcome.Reject("should-not-publish"));
        check(
            countMismatch is { Status: HistoryCommitStatus.Rejected, Reason: "history-commit-count-mismatch" },
            $"⑧声明 2 条实收 1 条＝history-commit-count-mismatch（实际 {countMismatch.Reason}）");

        // 孤儿回收：模拟上一个 Worker 进程留下的暂存（mtime 很旧）。
        var orphan = Path.Combine(stageRoot, "batch-orphan");
        Directory.CreateDirectory(orphan);
        var orphanChunk = Path.Combine(orphan, "000000.chunk");
        File.WriteAllText(orphanChunk, "{}");
        var old = DateTime.UtcNow.AddHours(-2);
        File.SetLastWriteTimeUtc(orphanChunk, old);
        Directory.SetLastWriteTimeUtc(orphan, old);
        // 用一个真实时钟 + 1 ms 保留期的实例回收：不能用假时钟，否则「现在」与文件 mtime 不在同一时间轴上。
        var reaper = new HistoryStaging(scope, stageRoot, TimeSpan.FromMilliseconds(1), null, log);
        check(reaper.RecoverOrphans() >= 1 && !Directory.Exists(orphan), "⑨Worker 重启后回收未提交暂存（按 mtime 判过期）");
    }

    /// <summary>⑩OCR 缺二进制稳定降级（50 ms 内） / ⑪超限与格式被拒。</summary>
    private static void Ocr(Action<bool, string> check, string root)
    {
        var dataRoot = Path.Combine(root, "ocr-data");
        Directory.CreateDirectory(dataRoot);
        var png = Path.Combine(dataRoot, "tiny.png");
        File.WriteAllBytes(png, Png(100, 60));

        // 把引擎搜索钉成空：机器上装没装 tesseract 都不影响这条断言的结论。
        var started = Stopwatch.StartNew();
        var recognized = GachaOcr.TryRecognize(png, dataRoot, pathOverride: string.Empty, out var text, out var reason);
        started.Stop();
        check(
            !recognized && reason == "ocr-unavailable" && text.Length == 0,
            $"⑩找不到 tesseract＝ocr-unavailable 且不抛异常（实际 {reason ?? "成功"}）");
        check(started.ElapsedMilliseconds < 50, $"⑩缺二进制在 50 ms 内返回（实测 {started.ElapsedMilliseconds} ms）");

        // 本机真实情况：没装就再确认一次降级；装了就把真识别交给人工/CI，不当成门禁。
        if (OcrHostRunner.Locate(dataRoot: null) is { } systemBinary)
        {
            Console.WriteLine($"  note 本机已装 tesseract（{systemBinary}）：真识别验收由人工/CI 做，这里不断言识别质量");
        }
        else
        {
            var again = GachaOcr.TryRecognize(png, dataRoot, out _, out var missing);
            check(!again && missing == "ocr-unavailable", "⑩本机缺 tesseract 时同样稳定降级成 ocr-unavailable");
        }

        // 像素超限：6000×4000 = 2400 万像素，文件只有几十字节——只看文件大小是挡不住的。
        var huge = Path.Combine(dataRoot, "huge-pixels.jpg");
        File.WriteAllBytes(huge, Png(6000, 4000));
        check(
            !GachaOcr.TryRecognize(huge, dataRoot, string.Empty, out _, out var pixelReason) && pixelReason == "ocr-image-too-large",
            $"⑪超过 2000 万像素被拒（按文件头判，扩展名不作数；实际 {pixelReason ?? "成功"}）");

        // 字节超限：20 MiB + 1 的稀疏文件。
        var fat = Path.Combine(dataRoot, "fat.png");
        using (var stream = new FileStream(fat, FileMode.Create, FileAccess.Write))
        {
            var header = Png(1, 1);
            stream.Write(header, 0, header.Length);
            stream.SetLength(GachaLimits.MaxImageBytes + 1);
        }

        check(
            !GachaOcr.TryRecognize(fat, dataRoot, string.Empty, out _, out var sizeReason) && sizeReason == "ocr-image-too-large",
            $"⑪超过 20 MiB 被拒（实际 {sizeReason ?? "成功"}）");

        // 非 PNG/JPEG 头：GIF 冒充 .png。
        var gif = Path.Combine(dataRoot, "not-an-image.png");
        File.WriteAllBytes(gif, Encoding.ASCII.GetBytes("GIF89a"));
        check(
            !GachaOcr.TryRecognize(gif, dataRoot, string.Empty, out _, out var formatReason) && formatReason == "ocr-image-format",
            $"⑪非 PNG/JPEG 文件头被拒（实际 {formatReason ?? "成功"}）");

        // 截断 PNG：签名对、IHDR 缺失。
        var truncated = Path.Combine(dataRoot, "truncated.png");
        File.WriteAllBytes(truncated, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D]);
        check(
            !GachaOcr.TryRecognize(truncated, dataRoot, string.Empty, out _, out var truncatedReason) && truncatedReason == "ocr-image-truncated",
            $"⑪截断的 PNG 被拒（实际 {truncatedReason ?? "成功"}）");
    }

    // ── 夹具 ────────────────────────────────────────────────────────────────

    private static (BusinessStore? Store, HistoryLedger? Ledger) Open(AccountScope scope, AgentLog log)
    {
        var opened = BusinessStore.Open(scope, BusinessStoreKinds.History, log);
        if (opened.Store is not { } store) return (null, null);
        HistoryLedger.EnsureSchema(store);
        return (store, new HistoryLedger(store, log));
    }

    private static IReadOnlyList<GachaRecord> OneRecord(AccountScope scope, long sourceId)
        => [new GachaRecord(sourceId, scope.RegionId, "standard", "星尘", GachaRarity.R,
            new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.Zero), 480, GachaTimePrecision.Second, "json-v1", "json")];

    /// <summary>JSON v1 载荷（与 <see cref="GachaParser"/> 同口径：<c>at</c> 必须自带偏移）。</summary>
    private static string Payload(params (string Id, string Pool, string Item, int Rarity, string At)[] rows)
    {
        var builder = new StringBuilder("{\"schema\":\"xingyuan.gacha/1\",\"items\":[");
        for (var index = 0; index < rows.Length; index++)
        {
            var (id, pool, item, rarity, at) = rows[index];
            if (index > 0) builder.Append(',');
            builder.Append("{\"id\":\"").Append(id)
                .Append("\",\"pool\":\"").Append(pool)
                .Append("\",\"item\":\"").Append(item)
                .Append("\",\"rarity\":").Append(rarity)
                .Append(",\"at\":\"").Append(at)
                .Append("\"}");
        }

        return builder.Append("]}").ToString();
    }

    /// <summary>造一张只有头部的 PNG（签名 + IHDR），足以让限额判定读到宽高。</summary>
    private static byte[] Png(int width, int height)
    {
        var buffer = new byte[33];
        byte[] signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        signature.CopyTo(buffer, 0);
        buffer[11] = 13; // IHDR 数据长度
        buffer[12] = (byte)'I';
        buffer[13] = (byte)'H';
        buffer[14] = (byte)'D';
        buffer[15] = (byte)'R';
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(16, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(20, 4), (uint)height);
        buffer[24] = 8; // 位深
        buffer[25] = 6; // RGBA
        return buffer;
    }

    private static void TryDelete(string root)
    {
        try
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 删不掉不算用例失败，但要说清楚留了什么，下次排查看得到。
            Console.WriteLine($"  note 用例临时目录未能删除（{ex.Message}）：{root}");
        }
    }

    /// <summary>手调时钟：暂存保留期按分钟算，用例不能真等 10 分钟。</summary>
    private sealed class ManualClock(DateTimeOffset start)
    {
        public DateTimeOffset Now { get; private set; } = start;

        public void Advance(TimeSpan delta) => Now += delta;
    }
}
