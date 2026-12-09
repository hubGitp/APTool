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
    /// <summary>首次导入的上限（文件数）：再多也不值得把启动拖成一次迁移作业，剩下的按需再导。</summary>
    public const int MaxImportFiles = 5_000;

    private const string ImportedMetaKey = "jsonl_imported_at";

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
        try
        {
            var store = SqliteRunStore.Open(dbPath);
            var imported = ImportJsonl(store, runsDirectory, log);
            return new RunLedgerOpenResult(store, store.RebuildFromDisk(), imported, null);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            var reason = Classify(ex);
            log.Warn($"run store: sqlite 不可用（{reason}）：{ex.Message}");
            // 原生库缺失不是库的问题，改名只会白白留一堆垃圾文件。
            if (reason != "native-missing") Quarantine(dbPath, log);
            var jsonl = new JsonlRunStore(runsDirectory, reason);
            return new RunLedgerOpenResult(jsonl, jsonl.RebuildFromDisk(), 0, reason);
        }
    }

    /// <summary>
    /// 一次性导入：库还没导过 <c>runs/</c> 下的台账时才导。幂等（run_id 主键 + INSERT OR IGNORE），
    /// 导入只迁 run / step 两级事实，事件级历史仍留在原文件里。
    /// </summary>
    private static int ImportJsonl(SqliteRunStore store, string runsDirectory, AgentLog log)
    {
        if (store.GetMeta(ImportedMetaKey) is not null) return 0;
        if (!Directory.Exists(runsDirectory))
        {
            store.SetMeta(ImportedMetaKey, Stamp());
            return 0;
        }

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

        var ledgers = new List<RunLedger>();
        foreach (var file in files.Take(MaxImportFiles))
        {
            if (!JsonlLedgerReader.TryReadEvents(file, out var events, out var tooLarge, out _)) continue;
            if (tooLarge || events.Count == 0) continue;

            var ledger = JsonlLedgerReader.BuildLedger(string.Empty, events, Array.Empty<StepCheckpoint>(), null);
            if (ledger.Record.RunId.Length == 0) continue;
            ledgers.Add(ledger);
        }

        var imported = ledgers.Count == 0 ? 0 : store.ImportAll(ledgers);
        store.SetMeta(ImportedMetaKey, Stamp());
        if (imported > 0) log.Info($"run store: 已从 JSONL 导入 {imported} 个运行（原文件保留，可回退）");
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
