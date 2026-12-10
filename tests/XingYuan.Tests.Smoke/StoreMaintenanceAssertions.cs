using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;

/// <summary>
/// 1-11：库体量治理断言。查的是「删得对不对」，不是「SQL 写得像不像」：
///
/// 1. 默认策略在正常体量下**必须一行都不删**（治理不该在升级当天就吃掉历史）；
/// 2. 真删的时候三张表一起删干净，不留孤儿行，也不把一次运行删成半份；
/// 3. 未收尾的运行（可续证据）与保留窗口内的运行**任何策略都删不到**；
/// 4. 预算到点就收工，但必须如实标记，下次启动接着删得完；
/// 5. 出任何异常只留痕，台账照常可读。
/// </summary>
internal static class StoreMaintenanceAssertions
{
    private const string TaskId = "assert.maintain";

    public static void Run(Action<bool, string> check)
    {
        DefaultPolicyTouchesNothing(check);
        CascadesWholeRuns(check);
        NeverPrunesUnfinished(check);
        HonoursBudget(check);
        CapsEventRows(check);
        FailureLeavesTrace(check);
    }

    /// <summary>默认 2000 次运行 / 90 天：小库上必须是彻底的 no-op，且不拖预算。</summary>
    private static void DefaultPolicyTouchesNothing(Action<bool, string> check)
    {
        WithStore((store, path) =>
        {
            store.RunStarted(TaskId, "keep-1");
            store.Step("keep-1", "s0", TaskRunStatus.Succeeded);
            store.RunFinished("keep-1", TaskRunStatus.Succeeded);

            var report = store.Maintain();
            check(!report.Any && !report.Skipped && report.Note is null,
                $"默认策略不碰正常体量的库（runs={report.RunsDeleted} steps={report.StepsDeleted} " +
                $"events={report.EventsDeleted} skipped={report.Skipped} note={report.Note ?? "-"}）");
            check(report.ElapsedMs < RunRetention.Default.BudgetMs,
                $"小库维护在预算内（{report.ElapsedMs}ms < {RunRetention.Default.BudgetMs}ms）");
            check(store.TryLoadLedger("keep-1", out var ledger, out var why) && ledger.HasEnd && ledger.DoneSteps == 1,
                $"维护没动到窗口内的运行（done={ledger?.DoneSteps} hasEnd={ledger?.HasEnd} why={why}）");
        });
    }

    /// <summary>真删的时候：三张表一起删、留最新、被删的运行读回 not-found 而不是半份。</summary>
    private static void CascadesWholeRuns(Action<bool, string> check)
    {
        WithStore((store, path) =>
        {
            for (var i = 1; i <= 5; i++)
            {
                var run = $"run-{i}";
                store.RunStarted(TaskId, run);
                store.Step(run, "s0", TaskRunStatus.Succeeded);
                store.Step(run, "s1", TaskRunStatus.Succeeded);
                store.RunFinished(run, TaskRunStatus.Succeeded);
            }

            // 「继续上次」只列可续的运行：留一次未收尾的，裁剪绝不能把它删成悬空项。
            store.RunStarted(TaskId, "open-1");
            store.Step("open-1", "s0", TaskRunStatus.Succeeded);

            var report = store.Maintain(new RunRetention(KeepRuns: 1, KeepDays: 0, BudgetMs: 5_000));
            check(report.RunsDeleted == 4, $"窗口外 4 次运行被删（deleted={report.RunsDeleted}）");
            check(report.StepsDeleted == 8, $"步骤随运行级联删除（deleted={report.StepsDeleted} 期望 8）");
            // 每次运行 4 条事件：run.start + 2 个 step + run.end。
            check(report.EventsDeleted == 16, $"事件随运行级联删除（deleted={report.EventsDeleted} 期望 16）");

            check(store.TryLoadLedger("run-5", out var kept, out var keptWhy) && kept.HasEnd && kept.DoneSteps == 2,
                $"保留最新那次运行且内容完整（done={kept?.DoneSteps} hasEnd={kept?.HasEnd} why={keptWhy}）");
            var missing = store.TryLoadLedger("run-1", out _, out var why) ? "读到了" : why;
            check(missing == "not-found", $"被删的运行读回 not-found 而不是半份台账（why={missing}）");
            var candidates = store.RecentRuns(10);
            check(candidates.Count == 1 && store.TryLoadLedger(candidates[0].Run.RunId, out _, out _),
                $"「继续上次」只剩那条可续的、且台账仍读得到（count={candidates.Count} " +
                $"id={(candidates.Count > 0 ? candidates[0].Run.RunId : "-")}）");

            var orphans = Count(path, "SELECT (SELECT count(*) FROM steps WHERE run_id NOT IN (SELECT run_id FROM runs)) " +
                "+ (SELECT count(*) FROM events WHERE run_id NOT IN (SELECT run_id FROM runs));");
            check(orphans == 0, $"级联删除不留孤儿行（steps+events 孤儿 {orphans} 条）");
            check(Text(path, "PRAGMA quick_check;") == "ok", "裁剪后库结构仍然完好（quick_check=ok）");
        });
    }

    /// <summary>未收尾的运行是「可续证据」：任何策略都删不到，且删完仍判 interrupted。</summary>
    private static void NeverPrunesUnfinished(Action<bool, string> check)
    {
        WithStore((store, path) =>
        {
            store.RunStarted(TaskId, "old-done");
            store.Step("old-done", "s0", TaskRunStatus.Succeeded);
            store.RunFinished("old-done", TaskRunStatus.Succeeded);

            store.RunStarted(TaskId, "open-run");
            store.Step("open-run", "s0", TaskRunStatus.Succeeded);

            store.RunStarted(TaskId, "new-done");
            store.Step("new-done", "s0", TaskRunStatus.Succeeded);
            store.RunFinished("new-done", TaskRunStatus.Succeeded);

            var report = store.Maintain(new RunRetention(KeepRuns: 1, KeepDays: 0, BudgetMs: 5_000, MaxEvents: 0));
            check(store.TryLoadLedger("open-run", out var open, out var openWhy) && !open.HasEnd && open.Record.Error == "interrupted",
                $"未收尾运行删不到且仍判可续（hasEnd={open?.HasEnd} error={open?.Record.Error} why={openWhy}）");
            check(store.TryLoadLedger("new-done", out _, out _) && !store.TryLoadLedger("old-done", out _, out _),
                $"窗口内最新那次保留、更早的已收尾被删（deleted={report.RunsDeleted}）");
        });
    }

    /// <summary>预算到点必须收工且如实标记；下一次启动能接着删完。</summary>
    private static void HonoursBudget(Action<bool, string> check)
    {
        WithStore((store, path) =>
        {
            const int total = 5_000;
            for (var i = 0; i < total; i++)
            {
                store.RunStarted(TaskId, $"b-{i:000}");
                store.RunFinished($"b-{i:000}", TaskRunStatus.Succeeded);
            }

            var skipped = store.Maintain(new RunRetention(KeepRuns: 0, KeepDays: 0, BudgetMs: 0, MaxEvents: 0));
            check(skipped.Skipped && !skipped.Any, $"预算为 0 整轮跳过（skipped={skipped.Skipped} deleted={skipped.RunsDeleted}）");
            check(Count(path, "SELECT count(*) FROM runs;") == total, "跳过时一行都没删");

            var tiny = store.Maintain(new RunRetention(KeepRuns: 0, KeepDays: 0, BudgetMs: 1, MaxEvents: 0));
            check(tiny.Partial || tiny.RunsDeleted == total,
                $"提前收工必须标 partial，不能静默半途而废（partial={tiny.Partial} deleted={tiny.RunsDeleted} “{tiny.Describe()}”）");
            var orphans = Count(path, "SELECT count(*) FROM steps WHERE run_id NOT IN (SELECT run_id FROM runs);");
            check(orphans == 0, $"中途收工也不留孤儿行（孤儿 {orphans} 条）");

            var rest = store.Maintain(new RunRetention(KeepRuns: 0, KeepDays: 0, BudgetMs: 5_000, MaxEvents: 0));
            check(tiny.RunsDeleted + rest.RunsDeleted == total,
                $"下次启动接着删完，两次合计 {tiny.RunsDeleted}+{rest.RunsDeleted}={tiny.RunsDeleted + rest.RunsDeleted} / {total}");
        });
    }

    /// <summary>事件行数封顶：只删已收尾运行的事件，进行中的时间线必须完整。</summary>
    private static void CapsEventRows(Action<bool, string> check)
    {
        WithStore((store, path) =>
        {
            for (var i = 1; i <= 3; i++)
            {
                var run = $"fin-{i}";
                store.RunStarted(TaskId, run);
                store.Step(run, "s0", TaskRunStatus.Succeeded);
                store.RunFinished(run, TaskRunStatus.Succeeded);
            }

            // 进行中的一次：start + 2 个 step，共 3 条事件，位置在 id 10~12。
            store.RunStarted(TaskId, "open-run");
            store.Step("open-run", "s0", TaskRunStatus.Succeeded);
            store.Step("open-run", "s1", TaskRunStatus.Succeeded);

            var report = store.Maintain(new RunRetention(KeepRuns: 10_000, KeepDays: 0, BudgetMs: 5_000, MaxEvents: 6, EventKeepMin: 1));
            check(report.EventsDeleted == 6, $"超出上限的 6 条旧事件被删（deleted={report.EventsDeleted}）");
            check(Count(path, "SELECT count(*) FROM events;") == 6, $"事件表停在 6 条（{Count(path, "SELECT count(*) FROM events;")}）");
            check(Count(path, "SELECT count(*) FROM events WHERE run_id = 'open-run';") == 3,
                $"进行中运行的事件一条没少（{Count(path, "SELECT count(*) FROM events WHERE run_id = 'open-run';")}/3）");
            check(store.ReadRecentEvents(50).Count == 6, $"时间线仍读得到剩下的 6 条（{store.ReadRecentEvents(50).Count}）");
            check(Count(path, "SELECT count(*) FROM runs;") == 4, "事件封顶不牵连 runs");
        });
    }

    /// <summary>表被改名这种硬失败：只 WARN 留痕，绝不把启动拖下水。</summary>
    private static void FailureLeavesTrace(Action<bool, string> check)
    {
        WithStore((store, path) =>
        {
            store.RunStarted(TaskId, "live-run");
            store.Step("live-run", "s0", TaskRunStatus.Succeeded);

            Exec(path, "ALTER TABLE events RENAME TO events_gone;");
            var report = store.Maintain(new RunRetention(KeepRuns: 0, KeepDays: 0, BudgetMs: 5_000));
            check(!report.Any && report.Note is not null,
                $"表不可用时留痕不抛（deleted={report.RunsDeleted} note={report.Note ?? "-"}）");
            check(store.TryLoadLedger("live-run", out var ledger, out var why) && ledger.DoneSteps == 1,
                $"维护失败后台账照常可读（done={ledger?.DoneSteps} why={why}）");
        });
    }

    private static void WithStore(Action<SqliteRunStore, string> body)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"xy-maintain-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "runs.db");
        try
        {
            using var store = SqliteRunStore.Open(dbPath);
            body(store, dbPath);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* 清理失败无所谓 */ }
        }
    }

    private static SqliteConnection Side(string dbPath)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 5,
        }.ToString());
        db.Open();
        using (var pragma = db.CreateCommand())
        {
            pragma.CommandText = "PRAGMA busy_timeout=5000;";
            pragma.ExecuteNonQuery();
        }

        return db;
    }

    private static long Count(string dbPath, string sql)
    {
        using var db = Side(dbPath);
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
    }

    private static string? Text(string dbPath, string sql)
    {
        using var db = Side(dbPath);
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() as string;
    }

    private static void Exec(string dbPath, string sql)
    {
        using var db = Side(dbPath);
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
