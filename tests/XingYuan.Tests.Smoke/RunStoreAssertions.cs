using System.Diagnostics;
using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;

/// <summary>
/// 1-9：运行台账双实现断言（JSONL 与 SQLite 跑同一批用例）。
///
/// 换存储实现最容易出的错不是“存不下来”，而是语义悄悄变了：重试的步骤被算两次、
/// 没有 <c>run.end</c> 的运行被当成正常结束、零步运行混进「继续上次」。所以这里不测 API，
/// 只测四条外部可见的行为，并且对两个实现各跑一遍——任何一条分叉都算失败。
/// </summary>
internal static class RunStoreAssertions
{
    private const string TaskId = "assert.store";
    private const string ChildRunId = "kill-child";

    public static void Run(Action<bool, string> check)
    {
        foreach (var impl in new[] { RunLedgerKinds.Jsonl, RunLedgerKinds.Sqlite })
        {
            var dir = Path.Combine(Path.GetTempPath(), $"xy-store-{impl}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                RunGroup(impl, dir, check);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* 清理失败无所谓 */ }
            }
        }
    }

    /// <summary>
    /// 强杀恢复断言的子进程入口：写 3 步、不开 run.end，然后挂住等父进程杀掉。
    /// 规格形如 <c>sqlite:C:\tmp\x</c>。
    /// </summary>
    public static int RunChild(string spec)
    {
        var parts = spec.Split(':', 2);
        if (parts.Length != 2) return 2;

        var (impl, dir) = (parts[0], parts[1]);
        using var store = Create(impl, dir);
        store.RunStarted(TaskId, ChildRunId);
        // strict：JSONL 非 strict 时最后 ≤31 行还在进程缓冲里，被杀就该丢（那是设计，不是缺陷）。
        // 这一条要验的是“strict 承诺的逐条落盘”，所以两个实现都开 strict 再杀。
        store.SetStrictFsync(ChildRunId);
        for (var i = 0; i < 3; i++) store.Step(ChildRunId, $"c{i}", TaskRunStatus.Succeeded);
        File.WriteAllText(Path.Combine(dir, "child-ready"), "1");
        Thread.Sleep(TimeSpan.FromSeconds(60));
        return 0;
    }

    private static void RunGroup(string impl, string dir, Action<bool, string> check)
    {
        // 1) 64 步落盘，重新打开（新进程视角）后仍读得回：检查点以磁盘为准。
        using (var store = Create(impl, dir))
        {
            store.RunStarted(TaskId, "big");
            for (var i = 0; i < 64; i++) store.Step("big", $"s{i:00}", TaskRunStatus.Succeeded);
            store.RunFinished("big", TaskRunStatus.Succeeded);
        }

        using (var store = Create(impl, dir))
        {
            var (ok, ledger, why) = Load(store, "big");
            check(ok && ledger?.Steps.Count == 64 && ledger?.HasEnd == true && ledger?.DoneSteps == 64,
                $"[{impl}] 64 步全部落盘、收尾标记与完成数一致（steps={ledger?.Steps.Count} hasEnd={ledger?.HasEnd} why={why}）");

            // 2) 同一步重试（Running→Succeeded）只留最后一条，不重复计数。
            store.RunStarted(TaskId, "retry");
            store.Step("retry", "click", TaskRunStatus.Running);
            store.Step("retry", "click", TaskRunStatus.Succeeded, "第二轮");
            var (retryOk, retry, _) = Load(store, "retry");
            var clicks = retry?.Steps.Count(s => s.StepId == "click") ?? 0;
            check(retryOk && clicks == 1 && retry?.DoneSteps == 1, $"[{impl}] 同一步重试只留一条（count={clicks}）");

            // 3) 没有 run.end = 上一进程没收尾：中断且可续。
            store.RunStarted(TaskId, "interrupted");
            store.Step("interrupted", "a", TaskRunStatus.Succeeded);
            store.Step("interrupted", "b", TaskRunStatus.Running);
        }

        using (var store = Create(impl, dir))
        {
            var (ok, ledger, why) = Load(store, "interrupted");
            check(ok && ledger?.HasEnd == false && ledger.Record.Error == "interrupted",
                $"[{impl}] 没有 run.end 判中断且可续（hasEnd={ledger?.HasEnd} reason={ledger?.Record.Error} why={why}）");

            // 4) 「继续上次」：零步运行不进列表、按开始时间倒序、max 生效。
            store.RunStarted(TaskId, "zero-steps");
            for (var i = 0; i < 3; i++)
            {
                var runId = $"recent-{i}";
                store.RunStarted(TaskId, runId);
                store.Step(runId, "s0", TaskRunStatus.Succeeded);
                store.RunFinished(runId, TaskRunStatus.Succeeded);
                Thread.Sleep(5);
            }

            var top = store.RecentRuns(2);
            check(top.Count == 2 && top[0].Run.RunId == "recent-2" && top[1].Run.RunId == "recent-1",
                $"[{impl}] 最近运行按开始时间倒序且 max 生效（{string.Join(",", top.Select(t => t.Run.RunId))}）");
            check(!store.RecentRuns(10).Any(s => s.Run.RunId == "zero-steps"),
                $"[{impl}] 零步运行不进续跑列表");

            // 5) 大台账不再有 200k 行 / 8MB 天花板：SQLite 侧不该再出现 ledger-too-large，
            //    顺带把单步耗时量出来（宽松门禁，防磁盘抖动假红）。
            var watch = Stopwatch.StartNew();
            store.RunStarted(TaskId, "many");
            for (var i = 0; i < 5_000; i++) store.Step("many", $"m{i:0000}", TaskRunStatus.Succeeded);
            watch.Stop();
            var (manyOk, many, manyWhy) = Load(store, "many");
            var avgMs = watch.Elapsed.TotalMilliseconds / 5_000;
            check(manyOk && many?.Steps.Count == 5_000 && manyWhy != "ledger-too-large",
                $"[{impl}] 5000 步台账照样可读且不判 too-large（steps={many?.Steps.Count} why={manyWhy}）");
            check(avgMs < 5, $"[{impl}] 单步写入均值 {avgMs:0.000}ms < 5ms");

            // 8) strict 档位：开了逐条提交后，已写步骤必须能被新实例读回。
            store.RunStarted(TaskId, "strict");
            store.SetStrictFsync("strict");
            store.Step("strict", "irreversible", TaskRunStatus.Succeeded);
            var (strictOk, strict, _) = Load(store, "strict");
            check(strictOk && strict?.DoneSteps == 1, $"[{impl}] strict 档位下已写步骤可读回（done={strict?.DoneSteps}）");
        }

        KillAndRecover(impl, check);

        // 7) 导入幂等：同一份旧台账导两次，run 行数不变。
        ImportIdempotent(check);
    }

    /// <summary>强杀恢复：子进程写 3 步后被 <see cref="Process.Kill(bool)"/>，新实例仍读得回。</summary>
    private static void KillAndRecover(string impl, Action<bool, string> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"xy-kill-{impl}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var exe = Environment.ProcessPath;
            if (exe is null)
            {
                check(false, $"[{impl}] 强杀恢复：拿不到自身可执行文件路径");
                return;
            }

            using var child = Process.Start(new ProcessStartInfo(exe)
            {
                ArgumentList = { $"--store-child={impl}:{dir}" },
                UseShellExecute = false,
            });
            if (child is null)
            {
                check(false, $"[{impl}] 强杀恢复：子进程没起来");
                return;
            }

            var ready = Path.Combine(dir, "child-ready");
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (!File.Exists(ready) && DateTime.UtcNow < deadline && !child.HasExited) Thread.Sleep(20);
            var started = File.Exists(ready);
            child.Kill(entireProcessTree: true);
            child.WaitForExit(10_000);

            using var store = Create(impl, dir);
            var (ok, ledger, why) = Load(store, ChildRunId);
            check(started && ok && ledger?.HasEnd == false && ledger.DoneSteps == 3,
                $"[{impl}] 强杀后已提交的 3 步仍可读且判中断（done={ledger?.DoneSteps} hasEnd={ledger?.HasEnd} why={why}）");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* 清理失败无所谓 */ }
        }
    }

    /// <summary>导入幂等：`INSERT OR IGNORE` 保证同一份 JSONL 导两次不会长出第二条 run。</summary>
    private static void ImportIdempotent(Action<bool, string> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"xy-import-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var runsDir = Path.Combine(dir, "runs");
            using (var jsonl = new JsonlRunStore(runsDir))
            {
                jsonl.RunStarted(TaskId, "legacy");
                jsonl.Step("legacy", "s0", TaskRunStatus.Succeeded);
                jsonl.Step("legacy", "s1", TaskRunStatus.Succeeded);
                jsonl.RunFinished("legacy", TaskRunStatus.Canceled, "interrupted");
            }

            var dbPath = Path.Combine(dir, "runs.db");
            using var store = SqliteRunStore.Open(dbPath);
            var first = store.ImportAll(new[] { ReadRuns(runsDir)[0] });
            var second = store.ImportAll(ReadRuns(runsDir));
            var rows = store.RebuildFromDisk().Runs;
            check(first == 1 && second == 0 && rows == 1,
                $"[sqlite] 导入幂等：首次={first} 再次={second} 库内={rows}");
            check(store.TryLoadLedger("legacy", out var imported, out _) && imported.DoneSteps == 2,
                $"[sqlite] 导入后步骤数一致（done={imported.DoneSteps}）");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* 清理失败无所谓 */ }
        }
    }

    private static List<RunLedger> ReadRuns(string runsDir)
    {
        var ledgers = new List<RunLedger>();
        foreach (var file in Directory.GetFiles(runsDir, "*.jsonl"))
        {
            if (!JsonlLedgerReader.TryReadEvents(file, out var events, out var tooLarge, out _) || tooLarge) continue;
            ledgers.Add(JsonlLedgerReader.BuildLedger(string.Empty, events, Array.Empty<StepCheckpoint>(), null));
        }

        return ledgers;
    }

    private static IRunLedgerStore Create(string impl, string dir) => impl switch
    {
        RunLedgerKinds.Sqlite => SqliteRunStore.Open(Path.Combine(dir, "runs.db")),
        _ => new JsonlRunStore(dir),
    };

    /// <summary>读一次台账；读不到时给 null，断言里用 <c>ledger?.</c> 取字段，绝不半读。</summary>
    private static (bool Ok, RunLedger? Ledger, string? Why) Load(IRunLedgerStore store, string runId)
        => store.TryLoadLedger(runId, out var ledger, out var why) ? (true, ledger, why) : (false, null, why);
}
