using XingYuan.Core.Diagnostics;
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

        // 读不动的库不许把「导出诊断包」整条打挂：喂一个损坏库，ReadRecentEvents 必须返回空表而不是抛。
        var broken = TempDir("xy-timeline-broken");
        try
        {
            File.WriteAllBytes(Path.Combine(broken, "runs.db"), [1, 2, 3, 4]);
            var log = new AgentLog(Path.Combine(broken, "logs"), "timeline", recentLimit: 10);
            var opened = RunLedgerStores.Open(log, broken, RunLedgerKinds.Sqlite);
            using (opened.Store)
            {
                check(opened.Store.ReadRecentEvents(50).Count == 0,
                    "[fallback] 坏库读时间线不抛、返回空表（诊断包仍能导出）");
            }
        }
        finally
        {
            Cleanup(broken);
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
