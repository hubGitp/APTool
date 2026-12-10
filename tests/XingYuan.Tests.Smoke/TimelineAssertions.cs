using XingYuan.Core.Diagnostics;
using Microsoft.Data.Sqlite;
using XingYuan.Core.Logging;
using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;

// 1-10：诊断时间线改查库（events 表从「只写」变「可读」）。
// 两条实现跑同一批断言：SQLite 走 events 表的 id 序，JSONL 走「最近 N 份台账」——
// 口径一旦分叉，用户看到的就是「同一个包，换个存储就少几条时间线」。
internal static class TimelineAssertions
{
    private static readonly string[] Impls = [RunLedgerKinds.Sqlite, RunLedgerKinds.Jsonl];

    internal static void Run(Action<bool, string> check)
    {
        foreach (var impl in Impls)
        {
            var dir = TempDir($"xy-timeline-{impl}");
            try
            {
                using (var store = Create(impl, dir))
                {
                    store.RunStarted("timeline.a", "run-a");
                    store.Step("run-a", "s0", TaskRunStatus.Succeeded);
                    store.Step("run-a", "s1", TaskRunStatus.Failed, "boom");
                    store.RunFinished("run-a", TaskRunStatus.Failed, "boom");

                    store.RunStarted("timeline.b", "run-b");
                    store.Step("run-b", "s0", TaskRunStatus.Succeeded);
                    // 必须收尾才断言：JSONL 是 32 行一批的写缓冲，不 flush 就看不见；
                    // SQLite 是 WAL 提交即事实。这条差异属既有语义（1-9 已记录），不在本批范围内。
                    store.RunFinished("run-b", TaskRunStatus.Succeeded);

                    var all = store.ReadRecentEvents(200);
                    check(all.Count == 7, $"[{impl}] 时间线读得到两段的全部事件（{all.Count}）");
                    check(all[0].Kind == "run.start" && all[0].RunId == "run-a",
                        $"[{impl}] 最旧一条是第一段的 run.start（{all[0].Kind}/{all[0].RunId}）");
                    check(all[^1].Kind == "run.end" && all[^1].RunId == "run-b",
                        $"[{impl}] 最新一条是第二段的 run.end（{all[^1].Kind}/{all[^1].RunId}）");
                    check(all.Any(e => e.Kind == "run.end" && e.RunId == "run-a"),
                        $"[{impl}] run.end 也在时间线里");
                    check(all.Any(e => e.RunId == "run-a" && e.Detail == "boom"),
                        $"[{impl}] 失败原因跟着事件走");

                    var tail = store.ReadRecentEvents(2);
                    check(tail.Count == 2 && tail[^1].RunId == "run-b",
                        $"[{impl}] LIMIT 只留最后 2 条（{tail.Count}）");
                    check(store.ReadRecentEvents(0).Count == 0, $"[{impl}] limit=0 返回空表，不做全表扫");
                }
            }
            finally
            {
                Cleanup(dir);
            }
        }

        // 1) 整库不可用（8 字节垃圾）：Open 会降级到 JSONL，探针读空目录也不能抛。
        var broken = TempDir("xy-timeline-broken");
        try
        {
            File.WriteAllBytes(Path.Combine(broken, "runs.db"), [1, 2, 3, 4]);
            var log = new AgentLog(Path.Combine(broken, "logs"), "timeline", recentLimit: 10);
            var opened = RunLedgerStores.Open(log, broken, RunLedgerKinds.Sqlite);
            using (opened.Store)
            {
                check(opened.Store.ReadRecentEvents(50).Count == 0,
                    "[fallback] 整库不可用（已降级 JSONL）时读时间线不抛、返回空表");
            }
        }
        finally
        {
            Cleanup(broken);
        }

        // 2) 库本身是好的、只有 events 表读不动：这条才是 SqliteRunStore 自己的 catch（timeline-unreadable）。
        //    用 RunLedgerStores.Open 造不出来——quick_check 会先失败并整体降级成 JSONL，测到的就不是这条路。
        var live = TempDir("xy-timeline-live");
        try
        {
            var db = Path.Combine(live, "runs.db");
            using (var store = SqliteRunStore.Open(db))
            {
                store.RunStarted("timeline.c", "run-c");
                store.Step("run-c", "s0", TaskRunStatus.Succeeded);
                check(store.ReadRecentEvents(10).Count >= 2, "[sqlite] 基线：事件表可读");

                using (var side = new SqliteConnection($"Data Source={db}"))
                {
                    side.Open();
                    using var cmd = side.CreateCommand();
                    cmd.CommandText = "ALTER TABLE events RENAME TO events_gone";
                    cmd.ExecuteNonQuery();
                }

                var after = store.ReadRecentEvents(10);
                check(after.Count == 0, $"[sqlite] events 表读不动时返回空表而不是抛（{after.Count}）");
                check(store.Info.Fallback == "timeline-unreadable",
                    $"[sqlite] 时间线读失败就地标降级（storageFallback={store.Info.Fallback}）");
            }
        }
        finally
        {
            Cleanup(live);
        }
    }

    private static IRunLedgerStore Create(string impl, string dir) => impl switch
    {
        RunLedgerKinds.Sqlite => SqliteRunStore.Open(Path.Combine(dir, "runs.db")),
        _ => new JsonlRunStore(dir),
    };

    private static string TempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
