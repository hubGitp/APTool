using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using XingYuan.Core.Logging;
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

        // 降级 / 结构门槛 / 分批导入：与「双实现语义一致」是两码事，单独一组。
        RunStoreFallbackAssertions.Run(check);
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

    /// <summary>
    /// 一次性导入计时（<c>--bench-import=&lt;数据目录&gt;</c>）：数据目录下要有 <c>runs\\*.jsonl</c>。
    /// 日志里的 <c>import-took</c> 是 <c>ImportJsonl</c> 自己的计时，这里再给一个含开库的总耗时。
    ///
    /// 这个入口会**写库**（ImportAll + SetMeta），所以直接拒绝正式数据目录：把测速跑在用户真库上，
    /// 一次手滑就把 1558 份历史改写一遍，而它本来只是个开发工具。
    /// </summary>
    public static int BenchImport(string dataDir)
    {
        var prod = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XingYuan");
        if (Path.GetFullPath(dataDir).StartsWith(Path.GetFullPath(prod), StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"拒绝：--bench-import 指向正式数据目录（{dataDir}）。请先复制到临时目录再跑。");
            return 2;
        }

        var log = new AgentLog(Path.Combine(Path.GetTempPath(), "xy-bench-logs"), "bench",
            recentLimit: 50, toConsole: true);
        var watch = Stopwatch.StartNew();
        var opened = RunLedgerStores.Open(log, dataDir, RunLedgerKinds.Sqlite);
        watch.Stop();
        var kind = opened.Store.Info.Kind;
        Console.WriteLine($"bench: kind={kind} imported={opened.ImportedRuns} " +
            $"total={watch.ElapsedMilliseconds}ms degraded={opened.Degraded ?? "-"}");
        opened.Store.Dispose();
        return kind == RunLedgerKinds.Sqlite ? 0 : 1;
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

            // 4) 「继续上次」：零步运行不进列表、按开始时间倒序、max 生效；
            //    已正常跑完的不算可续（它们会白占配额，把更早那条真能续的挤出去）。
            store.RunStarted(TaskId, "zero-steps");
            for (var i = 0; i < 3; i++)
            {
                var runId = $"recent-{i}";
                store.RunStarted(TaskId, runId);
                store.Step(runId, "s0", TaskRunStatus.Succeeded);
                // 收尾但没成功（中断/失败）：这类才是「继续上次」的对象。
                store.RunFinished(runId, TaskRunStatus.Failed, "boom");
                Thread.Sleep(5);
            }

            var top = store.RecentRuns(2);
            check(top.Count == 2 && top[0].Run.RunId == "recent-2" && top[1].Run.RunId == "recent-1",
                $"[{impl}] 最近运行按开始时间倒序且 max 生效（{string.Join(",", top.Select(t => t.Run.RunId))}）");
            check(!store.RecentRuns(10).Any(s => s.Run.RunId == "zero-steps"),
                $"[{impl}] 零步运行不进续跑列表");

            store.RunStarted(TaskId, "done-run");
            store.Step("done-run", "s0", TaskRunStatus.Succeeded);
            store.RunFinished("done-run", TaskRunStatus.Succeeded);
            check(!store.RecentRuns(10).Any(s => s.Run.RunId == "done-run"),
                $"[{impl}] 已正常跑完的运行不进续跑列表（它不占候选配额）");

            // 5) 候选窗口不许被空跑占满：连续 25 条「起来了但一步没成」（环境坏 / 游戏没开时的典型形态）
            //    之后，更早那条可续运行仍要列得出来。旧实现只取 max*4 行候选再筛，这时列表会直接变空。
            store.RunStarted(TaskId, "older-resumable");
            store.Step("older-resumable", "s0", TaskRunStatus.Succeeded);
            for (var i = 0; i < 25; i++) store.RunStarted(TaskId, $"empty-{i:00}");
            var afterEmpty = store.RecentRuns(5);
            check(afterEmpty.Any(s => s.Run.RunId == "older-resumable"),
                $"[{impl}] 25 条空跑之后更早的可续运行仍列出（{string.Join(",", afterEmpty.Select(s => s.Run.RunId))}）");
            check(!afterEmpty.Any(s => s.Run.RunId.StartsWith("empty-", StringComparison.Ordinal)),
                $"[{impl}] 空跑（零成功步）不进续跑列表");

            // 6) 大台账不再有 200k 行 / 8MB 天花板：SQLite 侧不该再出现 ledger-too-large，
            //    顺带把单步耗时量出来（宽松门禁，防磁盘抖动假红）。
            //    量之前先钉死档位：strict 是连接级 PRAGMA，只要还剩一个 run 挂着，这 5000 步就全在
            //    synchronous=FULL 上跑——门禁照样绿，而常态写入慢成什么样就没人知道了。
            check(store.ActiveStrictRuns == 0,
                $"[{impl}] 单步写入测量跑在常态档位（active-strict={store.ActiveStrictRuns}）");
            var watch = Stopwatch.StartNew();
            store.RunStarted(TaskId, "many");
            for (var i = 0; i < 5_000; i++) store.Step("many", $"m{i:0000}", TaskRunStatus.Succeeded);
            watch.Stop();
            var (manyOk, many, manyWhy) = Load(store, "many");
            var avgMs = watch.Elapsed.TotalMilliseconds / 5_000;
            check(manyOk && many?.Steps.Count == 5_000 && manyWhy != "ledger-too-large",
                $"[{impl}] 5000 步台账照样可读且不判 too-large（steps={many?.Steps.Count} why={manyWhy}）");
            check(avgMs < 5, $"[{impl}] 单步写入均值 {avgMs:0.000}ms < 5ms");

            // 9) 「继续上次」不许随历史线性变慢：5000 步的库上 RecentRuns 仍必须走索引。
            //    这条守的是探活预算——QueryState 每秒问一次，扫全库就等于把 Worker 做成“假死”。
            var recentWatch = Stopwatch.StartNew();
            var recentTop = store.RecentRuns(5);
            recentWatch.Stop();
            check(recentTop.Count > 0 && recentWatch.Elapsed.TotalMilliseconds < 20,
                $"[{impl}] 5000 步库上 RecentRuns(5) {recentWatch.Elapsed.TotalMilliseconds:0.0}ms < 20ms（{recentTop.Count} 条）");

            // 8) strict 档位：开了逐条提交后，已写步骤必须能被新实例读回；而且开了就必须放得开。
            store.RunStarted(TaskId, "strict");
            store.SetStrictFsync("strict");
            store.Step("strict", "irreversible", TaskRunStatus.Succeeded);
            var (strictOk, strict, _) = Load(store, "strict");
            check(strictOk && strict?.DoneSteps == 1, $"[{impl}] strict 档位下已写步骤可读回（done={strict?.DoneSteps}）");
            check(store.ActiveStrictRuns == 1, $"[{impl}] strict 打开后登记在案（active={store.ActiveStrictRuns}）");
            // 正常收尾由 RunFinished 自动放开：收完还挂着，等于整个进程之后的每次提交都在 fsync。
            store.RunFinished("strict", TaskRunStatus.Succeeded);
            check(store.ActiveStrictRuns == 0, $"[{impl}] 收尾后 strict 自动放开（active={store.ActiveStrictRuns}）");

            // 10) 写第一行之前就被拒的运行（另一个任务正在跑 / input-busy）走不到 RunFinished，
            //     只能靠调用方 ClearStrictFsync 放开（TaskLauncher 的 finally 走的就是这条）；
            //     重复放开必须是空操作。
            store.RunStarted(TaskId, "strict-abort");
            store.SetStrictFsync("strict-abort");
            check(store.ActiveStrictRuns == 1, $"[{impl}] 被拒的 strict 也登记在案（active={store.ActiveStrictRuns}）");
            store.ClearStrictFsync("strict-abort");
            store.ClearStrictFsync("strict-abort");
            check(store.ActiveStrictRuns == 0,
                $"[{impl}] 未收尾的运行被显式放开后没有残留（active={store.ActiveStrictRuns}）");

            // 11) 同一 runId 重开：必须回到「未收尾」，不能留着上一次的 has_end / ended_at / error，
            //     否则续跑判据（HasEnd && Succeeded）会把一条正在跑的运行当成已完成。
            //     只对库实现断言：JSONL 第二次 run.start 还在写入缓冲里（不 fsync 就看不见），
            //     所以它在进程内的这条路本来就验不了；文件折叠语义由 JsonlReopenFolds 单独守。
            if (impl == RunLedgerKinds.Sqlite)
            {
                store.RunStarted(TaskId, "reopen");
                store.Step("reopen", "s0", TaskRunStatus.Succeeded);
                store.RunFinished("reopen", TaskRunStatus.Succeeded);
                store.RunStarted(TaskId, "reopen");
                var (reopenOk, reopened, reopenWhy) = Load(store, "reopen");
                check(reopenOk && reopened?.HasEnd == false && reopened?.Record.Error == "interrupted",
                    $"[{impl}] 同一 run 重开后回到未收尾（hasEnd={reopened?.HasEnd} error={reopened?.Record.Error} why={reopenWhy}）");
            }
        }

        if (impl == RunLedgerKinds.Sqlite)
        {
            BadTimestampDoesNotThrow(dir, check);
            RecentRunsNotDegradedByEmptyRuns(dir, check);
        }

        KillAndRecover(impl, check);

        // 7) 导入幂等：同一份旧台账导两次，run 行数不变。
        ImportIdempotent(check);

        // 13) JSONL 折叠：run.end 之后又来 run.start（同一 run 重开），收尾结论必须作废。
        JsonlReopenFolds(check);
    }


    /// <summary>
    /// JSONL 折叠的重开口径：事件流里最后一次 <c>run.start</c> 之后不该还留着上一次的 <c>run.end</c>。
    /// 直接喂事件、不碰文件——进程内那条路看不见重开的第二行（还在写入缓冲里）。
    /// </summary>
    private static void JsonlReopenFolds(Action<bool, string> check)
    {
        const string run = "reopen-jsonl";
        var events = new List<JsonlRunStore.RunEvent>
        {
            new("run.start", TaskId, run, TaskRunStatus.Running, null) { TaskId = TaskId },
            new("step", "s0", run, TaskRunStatus.Succeeded, null),
            new("run.end", string.Empty, run, TaskRunStatus.Succeeded, null),
            new("run.start", TaskId, run, TaskRunStatus.Running, null) { TaskId = TaskId },
        };

        var ledger = JsonlLedgerReader.BuildLedger(run, events, Array.Empty<StepCheckpoint>(), null);
        check(!ledger.HasEnd && ledger.Record.Error == "interrupted" && ledger.DoneSteps == 1,
            $"[jsonl] 重开后收尾结论作废（hasEnd={ledger.HasEnd} error={ledger.Record.Error} done={ledger.DoneSteps}）");
    }

    /// <summary>
    /// 手改库 / 外部工具写进来的时间戳不是 <c>"O"</c> 格式时，读路径不许抛：
    /// <see cref="SqliteRunStore.RecentRuns"/> 挂在 <c>QueryState</c> 上，最新 20 行里有一条坏的，
    /// 就会让每次状态查询都回 ok=false（Worker 活着，但状态卡 / 链进度 /「继续上次」全哑）。
    /// </summary>
    private static void BadTimestampDoesNotThrow(string dir, Action<bool, string> check)
    {
        var dbPath = Path.Combine(dir, "runs.db");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
               {
                   DataSource = dbPath,
                   Pooling = false,
                   DefaultTimeout = 5,
               }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            // 收尾但失败（has_end=1 / status=Failed）：这类本来就在「继续上次」候选里，
            // 正好把两条读路径（RecentRuns / TryLoadLedger）都逼到时间解析上。
            cmd.CommandText =
                "INSERT INTO runs(run_id,task_id,status,error,started_at,ended_at,has_end) " +
                "VALUES('bad-time','assert.store',3,'boom','not-a-time','also-bad',1);" +
                "INSERT INTO steps(run_id,step_id,status,detail,at) VALUES('bad-time','s0',2,NULL,'not-a-time');";
            cmd.ExecuteNonQuery();
        }

        using var store = SqliteRunStore.Open(dbPath);
        var recent = store.RecentRuns(5);
        check(recent.Any(r => r.Run.RunId == "bad-time"),
            $"[sqlite] 时间戳不是 O 格式时 RecentRuns 仍返回该运行（{recent.Count} 条）");
        check(store.TryLoadLedger("bad-time", out var ledger, out var why) && ledger.DoneSteps == 1,
            $"[sqlite] 时间戳坏行不影响 TryLoadLedger（done={ledger?.DoneSteps} why={why}）");
    }
    /// <summary>
    /// 「继续上次」的病理形态：最新一大批运行「起来了但一步没成」（游戏没开 / 首帧没来 / 中途被杀），
    /// 每行都有 step 行、但一条 Succeeded 都没有。这类行能过 <c>has_end/status</c> 过滤，却过不了 EXISTS，
    /// 于是扫描要为每一行去 steps 里找一次——没有 <c>steps_status(run_id,status)</c> 覆盖索引时，
    /// 这就是对 steps 的重复逐行聚合（实测 20k 运行 / 50 万步：241ms → 53ms）。
    ///
    /// 门禁钉的是量级不是精确毫秒：它要抓的是「有人把索引删了 / 把下推的过滤改回内存筛」。
    /// </summary>
    private static void RecentRunsNotDegradedByEmptyRuns(string dir, Action<bool, string> check)
    {
        var dbPath = Path.Combine(dir, "runs.db");
        const int emptyRuns = 3_000;
        const int stepsPerRun = 8;
        // 用未来时间戳让这批「零成功步」排在候选窗口的最前面：要测的正是「扫描必须先穿过它们」。
        var baseAt = new DateTimeOffset(2030, 3, 1, 0, 0, 0, TimeSpan.FromHours(8));

        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
               {
                   DataSource = dbPath,
                   Pooling = false,
                   DefaultTimeout = 5,
               }.ToString()))
        {
            db.Open();
            using var tx = db.BeginTransaction();

            // 两条语句分开执行：同一条命令里放两条 INSERT，循环里每次都会把 runs 那半条重跑一遍。
            using var runCmd = db.CreateCommand();
            runCmd.Transaction = tx;
            runCmd.CommandText =
                "INSERT INTO runs(run_id,task_id,status,error,started_at,ended_at,has_end) " +
                "VALUES($rid,'assert.store',$rst,'no-first-frame',$rat,NULL,1);";
            var runId = runCmd.Parameters.Add("$rid", SqliteType.Text);
            var status = runCmd.Parameters.Add("$rst", SqliteType.Integer);
            var startedAt = runCmd.Parameters.Add("$rat", SqliteType.Text);

            using var stepCmd = db.CreateCommand();
            stepCmd.Transaction = tx;
            stepCmd.CommandText =
                "INSERT INTO steps(run_id,step_id,status,detail,at) VALUES($id,$step,$sst,NULL,$at);";
            var id = stepCmd.Parameters.Add("$id", SqliteType.Text);
            var step = stepCmd.Parameters.Add("$step", SqliteType.Text);
            var sst = stepCmd.Parameters.Add("$sst", SqliteType.Integer);
            var at = stepCmd.Parameters.Add("$at", SqliteType.Text);

            for (var i = 0; i < emptyRuns; i++)
            {
                var runIdText = $"churn-{i:00000}";
                var atText = FormatTime(baseAt.AddSeconds(i));
                runId.Value = runIdText;
                status.Value = (int)TaskRunStatus.Failed;
                startedAt.Value = atText;
                runCmd.ExecuteNonQuery();

                id.Value = runIdText;
                at.Value = atText;
                sst.Value = (int)TaskRunStatus.Running;
                for (var s = 0; s < stepsPerRun; s++)
                {
                    step.Value = $"s{s}";
                    stepCmd.ExecuteNonQuery();
                }
            }

            // 更早的一条真能续的运行（一步成功、没有 run.end）：三千条挡在前面也必须列得出来。
            // 换个独立 run_id：这个库是 RunGroup 用的同一个临时库，别和前面用例的行撞主键。
            var ancestorAt = FormatTime(baseAt.AddDays(-1));
            runId.Value = "churn-ancestor";
            status.Value = (int)TaskRunStatus.Running;
            startedAt.Value = ancestorAt;
            runCmd.ExecuteNonQuery();
            id.Value = "churn-ancestor";
            step.Value = "s0";
            sst.Value = (int)TaskRunStatus.Succeeded;
            at.Value = ancestorAt;
            stepCmd.ExecuteNonQuery();
            tx.Commit();
        }

        using var store = SqliteRunStore.Open(dbPath);
        var watch = Stopwatch.StartNew();
        var recent = store.RecentRuns(5);
        watch.Stop();
        check(recent.Any(r => r.Run.RunId == "churn-ancestor"),
            $"[sqlite] 三千条零成功步之后更早的可续运行仍列出（{string.Join(",", recent.Select(r => r.Run.RunId))}）");
        check(watch.Elapsed.TotalMilliseconds < 50,
            $"[sqlite] 三千条零成功步挡着时 RecentRuns(5) {watch.Elapsed.TotalMilliseconds:0.0}ms < 50ms");
    }

    private static string FormatTime(DateTimeOffset at) => at.ToString("O", CultureInfo.InvariantCulture);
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
