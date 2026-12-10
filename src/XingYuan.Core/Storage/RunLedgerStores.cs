using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using XingYuan.Core.Logging;

namespace XingYuan.Core.Storage;

/// <summary>打开存储的结果：台账入口 + 回放报告 + 本次导入的 run 数 + 降级原因（正常为空）。</summary>
public sealed record RunLedgerOpenResult(IRunLedgerStore Store, RebuildReport Report, int ImportedRuns, string? Degraded);

/// <summary>
/// 运行台账的入口（1-9）：按 <c>--store</c> 建实现，首次启动把旧 JSONL 导进 SQLite，
/// 库坏了就改名留证并回退 JSONL。
///
/// 三条底线写在这里，而不是散在各处：
/// 1. 降级必须留痕（WARN + <see cref="RunStoreInfo.Fallback"/> 进状态快照），禁止静默重置台账；
/// 2. 坏库改名成 <c>runs.db.corrupt-&lt;时间戳&gt;</c>，不删不覆盖，事故可复盘；
/// 3. 用户已有的 <c>runs/*.jsonl</c> 一个都不动——回退 <c>--store=jsonl</c> 立刻可用。
/// </summary>
public static class RunLedgerStores
{
    /// <summary>
    /// 首次导入单批的文件数上限——只是给 WARN 用的量级提示，**不是**截断依据：
    /// 早先用它 <c>Take</c> 掉更旧的台账，结果是被截掉的永远进不了库（游标只会在剩下的窗口里前进）。
    /// 真正限制每次启动工作量的是 <see cref="ImportBudgetMs"/>，它天然分批且不会丢文件。
    /// </summary>
    public const int MaxImportFiles = 5_000;

    /// <summary>
    /// 每次启动留给导入的时间预算（毫秒）。实测 1558 份 ≈ 6 s：一次性导完会顶穿 App 的 10 秒握手，
    /// 所以每次启动只导一秒的量，剩下的靠 <see cref="ImportCursorKey"/> 续导。
    /// </summary>
    private const int ImportBudgetMs = 1_000;

    private const string ImportedMetaKey = "jsonl_imported_at";

    /// <summary>已导到哪个文件名（倒序推进）：下次启动从这里接着导更旧的。</summary>
    private const string ImportCursorKey = "jsonl_import_cursor";

    public static RunLedgerOpenResult Open(AgentLog log, string dataDirectory, string? requested)
    {
        var runsDirectory = Path.Combine(dataDirectory, "runs");
        var kind = RunLedgerKinds.Parse(requested);
        if (kind is null && requested is { Length: > 0 })
        {
            log.Warn($"run store: 认不出 --store={requested}，按默认 {RunLedgerKinds.Default} 走");
        }

        kind ??= RunLedgerKinds.Default;

        if (kind == RunLedgerKinds.Jsonl)
        {
            var jsonl = new JsonlRunStore(runsDirectory);
            return new RunLedgerOpenResult(jsonl, jsonl.RebuildFromDisk(), 0, null);
        }

        var dbPath = Path.Combine(dataDirectory, "runs.db");
        SqliteRunStore? store = null;
        try
        {
            store = SqliteRunStore.Open(dbPath, log);
            var imported = ImportJsonl(store, runsDirectory, log);
            // 1-11：先导入再治理。顺序有讲究——反过来，刚导进来的旧运行立刻落进裁剪窗口，
            // 用户看到的是「导完就没了」。治理自带预算且吞异常，失败不影响返回一个可用的 store。
            store.Maintain();
            return new RunLedgerOpenResult(store, store.RebuildFromDisk(), imported, null);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            // 半成品库的 WAL 句柄必须先放掉：留着它，后面回退写 JSONL 没问题，
            // 但下次启动改名/覆盖就会撞锁，用户会看到“库用不了又改不动”。
            store?.Dispose();
            store = null;

            var reason = Classify(ex);
            log.Warn($"run store: sqlite 不可用（{reason}）：{ex.Message}");
            // 只有真损坏才改名留证。原生库缺失不是库的问题；库被占用（busy）、
            // 路径一时打不开更不是——那种情况改名等于把健康历史藏起来。
            if (reason == "db-corrupt") Quarantine(dbPath, log);
            var jsonl = new JsonlRunStore(runsDirectory, reason);
            return new RunLedgerOpenResult(jsonl, jsonl.RebuildFromDisk(), 0, reason);
        }
    }

    /// <summary>
    /// 一次性导入：库还没导完 <c>runs/</c> 下的台账时才导。幂等（run_id 主键 + INSERT OR IGNORE），
    /// 导入只迁 run / step 两级事实，事件级历史仍留在原文件里。
    ///
    /// 分批不是优化而是硬要求：实测 1558 份要 ~6 s（每份 ~3.7 ms，多数花在 open 与杀软扫描），
    /// 一次性导完直接顶穿 App 的 10 秒握手 → App 判超时杀掉 Worker → 下次重来。所以每次启动只花
    /// 一秒左右，游标记住导到哪一份，下次接着导；先导最新的一批，升级后「继续上次」立刻可用。
    /// </summary>
    private static int ImportJsonl(SqliteRunStore store, string runsDirectory, AgentLog log)
    {
        if (store.GetMeta(ImportedMetaKey) is not null) return 0;
        if (!Directory.Exists(runsDirectory))
        {
            store.SetMeta(ImportedMetaKey, Stamp());
            return 0;
        }

        var watch = Stopwatch.StartNew();

        string[] files;
        try
        {
            files = Directory.GetFiles(runsDirectory, "*.jsonl");
        }
        catch (IOException)
        {
            // 目录读不了就下次再说：不写 meta，避免“导过”被记成事实。
            return 0;
        }

        // 导不全也要说清“差了多少”：否则用户以为历史都在库里，实际只进去一部分。
        // 注意这里只告警不截断：游标按文件名倒序推进，一旦把更旧的 Take 掉，它们就永远进不了库。
        if (files.Length > MaxImportFiles)
        {
            log.Info($"run store: JSONL 共 {files.Length} 份，超过 {MaxImportFiles} 份的单批提示量级，按每秒预算分批导入（原文件未动）");
        }

        // 文件名以时间戳开头：按序数倒排就是“从新到旧”。先导最近的，升级后「继续上次」马上有东西；
        // 游标记的是“已导到哪个文件名”，剩下更旧的下次启动接着导（新写入的台账排在游标之前，不受影响）。
        var ordered = files
            .Select(file => Path.GetFileName(file) ?? string.Empty)
            .OrderByDescending(name => name, StringComparer.Ordinal)
            .ToArray();

        var cursor = store.GetMeta(ImportCursorKey);
        var pending = cursor is null
            ? ordered
            : ordered.Where(name => string.CompareOrdinal(name, cursor) < 0).ToArray();

        var ledgers = new List<RunLedger>();
        var scanned = 0;
        var skipped = 0;
        string? reached = null;
        var left = 0;
        foreach (var name in pending)
        {
            // 至少导一份：哪怕单片就超预算，也要往前走，不然永远导不动。
            if (scanned > 0 && watch.ElapsedMilliseconds >= ImportBudgetMs)
            {
                left = pending.Length - scanned;
                break;
            }

            scanned++;
            reached = name;
            if (!JsonlLedgerReader.TryReadEvents(Path.Combine(runsDirectory, name), out var events, out var tooLarge, out _)
                || tooLarge || events.Count == 0)
            {
                skipped++;
                continue;
            }

            var ledger = JsonlLedgerReader.BuildLedger(string.Empty, events, Array.Empty<StepCheckpoint>(), null);
            if (ledger.Record.RunId.Length == 0)
            {
                skipped++;
                continue;
            }

            ledgers.Add(ledger);
        }

        if (skipped > 0)
        {
            log.Warn($"run store: {skipped}/{scanned} 份 JSONL 未导入（超大或解析失败），原文件保留可回退");
        }

        var parseMs = watch.ElapsedMilliseconds;
        var imported = ledgers.Count == 0 ? 0 : store.ImportAll(ledgers);
        // 游标与“导完”两个标记都只增不改写错的：导完才写 imported_at，否则下次启动继续。
        if (reached is not null) store.SetMeta(ImportCursorKey, reached);
        if (left == 0) store.SetMeta(ImportedMetaKey, Stamp());
        watch.Stop();
        if (imported > 0) log.Info($"run store: 已从 JSONL 导入 {imported} 个运行（原文件保留，可回退）");
        // 不管导进去几个都留一行：files 是目录份数，scanned 是这次实际读的份数，left 是还没导的；
        // parse / insert 拆开记，慢在“读文件”还是“写库”一眼能看出来。
        log.Info($"run store: import-took={watch.ElapsedMilliseconds}ms files={ordered.Length} " +
            $"scanned={scanned} imported={imported} skipped={skipped} left={left} " +
            $"parse={parseMs}ms insert={watch.ElapsedMilliseconds - parseMs}ms" +
            (left > 0 ? "（剩余下次启动继续）" : "（目录已导完）"));
        return imported;
    }

    /// <summary>坏库改名留证。改名失败只记 WARN 并继续回退：证据重要，但“起不来”更糟。</summary>
    private static void Quarantine(string dbPath, AgentLog log)
    {
        var stamp = DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            var path = dbPath + suffix;
            if (!File.Exists(path)) continue;
            try
            {
                File.Move(path, $"{dbPath}.corrupt-{stamp}{suffix}");
            }
            catch (IOException ex)
            {
                log.Warn($"run store: 坏库改名失败 {path}：{ex.Message}");
            }
            catch (UnauthorizedAccessException ex)
            {
                log.Warn($"run store: 坏库改名失败 {path}：{ex.Message}");
            }
        }
    }

    private static string Classify(Exception ex) => ex switch
    {
        InvalidDataException => "db-corrupt",
        // 11 = SQLITE_CORRUPT，26 = SQLITE_NOTADB：这两种才叫库坏了。
        SqliteException { SqliteErrorCode: 11 or 26 } => "db-corrupt",
        DllNotFoundException => "native-missing",
        BadImageFormatException => "native-missing",
        TypeInitializationException { InnerException: DllNotFoundException } => "native-missing",
        TypeInitializationException { InnerException: BadImageFormatException } => "native-missing",
        _ => "db-unavailable",
    };

    private static bool IsStorageFailure(Exception ex)
        => ex is SqliteException or InvalidDataException or IOException or UnauthorizedAccessException
            or DllNotFoundException or BadImageFormatException or TypeInitializationException;

    private static string Stamp() => DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture);
}
