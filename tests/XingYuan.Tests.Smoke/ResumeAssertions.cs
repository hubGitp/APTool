using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;

/// <summary>
/// 第 18 组：检查点续跑（1-3）。纯 Core，不需要 Worker —— 这一组只谈两件事：
/// “磁盘上那份台账能被读成什么事实”与“这份事实能不能变成一份合规的续跑计划”。
/// </summary>
internal static class ResumeAssertions
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-09T10:00:00+08:00");

    public static void Run(Action<bool, string> check)
    {
        Console.WriteLine("18) 检查点续跑与续跑计划（1-3）");
        var root = Path.Combine(Path.GetTempPath(), $"xy-resume-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            DiskWins(check, root);
            InterruptedIsResumable(check, root);
            BrokenLineSkipped(check, root);
            OldFormatTaskId(check, root);
            ZeroStepRunHidden(check, root);
            RunIdFromLine(check, root);
            PlanRules(check);
            ResumePolicyGate(check);
            WriterClosedAfterEnd(check, root);
            StrictFsyncVisible(check, root);
            ChainParser(check);
        }
        finally
        {
            // 清理失败无所谓：临时目录留给系统回收，不能因此判测试失败。
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    /// <summary>磁盘为准：第二个实例（内存里一条都没有）必须能读出第一个实例写的 250 步。</summary>
    private static void DiskWins(Action<bool, string> check, string root)
    {
        var dir = Path.Combine(root, "disk");
        const string runId = "run-250";
        using (var first = new JsonlRunStore(dir))
        {
            first.RunStarted("capture.longrun", runId);
            for (var i = 0; i < 250; i++)
            {
                first.Step(runId, $"sample.{i}", TaskRunStatus.Succeeded);
            }
        }

        using var second = new JsonlRunStore(dir);
        var report = second.RebuildFromDisk();
        var loaded = second.TryLoadLedger(runId, out var ledger, out var reason);
        check(loaded && reason is null, $"第二实例能读到台账（{reason ?? "ok"}）");
        // 250 > 200：以前内存里裁到 200 条，前 50 步会被当成没跑过而重跑。
        check(loaded && ledger.DoneSteps == 250, $"磁盘为准：读到 250 步（{(loaded ? ledger.DoneSteps : 0)}）");
        check(loaded && ledger.Record.TaskId == "capture.longrun", "run.start 里的 taskId 被读回");
        check(report.Runs == 1 && report.BadLines == 0, $"回放统计（runs={report.Runs} bad={report.BadLines} {report.ElapsedMs}ms）");
        check(second.LoadCheckpoints(runId).Count == 250, "LoadCheckpoints 与台账同口径（向后兼容）");
    }

    /// <summary>没有 run.end 的运行 = 上次没正常收尾：按“中断且可续”处理，正是最该续的一批。</summary>
    private static void InterruptedIsResumable(Action<bool, string> check, string root)
    {
        var dir = Path.Combine(root, "interrupted");
        const string runId = "run-cut";
        using (var store = new JsonlRunStore(dir))
        {
            store.RunStarted("t.cut", runId);
            store.Step(runId, "a", TaskRunStatus.Succeeded);
            // 故意不写 run.end：模拟进程被杀 / 用户关窗口。
        }

        using var reader = new JsonlRunStore(dir);
        reader.RebuildFromDisk();
        reader.TryLoadLedger(runId, out var ledger, out _);
        check(!ledger.HasEnd, "没有 run.end → HasEnd=false");
        check(ledger.Record.Status == TaskRunStatus.Canceled, $"无收尾按取消处理（{ledger.Record.Status}）");
        check(ledger.Record.Error == "interrupted", $"原因是 interrupted（{ledger.Record.Error}）");
        var recent = reader.RecentRuns();
        check(recent.Count == 1 && recent[0].Run.RunId == runId && !recent[0].HasEnd,
            $"断裂运行进「可续」列表（{recent.Count} 条）");
    }

    /// <summary>崩溃时最后一行常是半截：跳过并计数，其余步骤照读，不能整份台账作废。</summary>
    private static void BrokenLineSkipped(Action<bool, string> check, string root)
    {
        var dir = Path.Combine(root, "broken");
        const string runId = "run-bad";
        using (var store = new JsonlRunStore(dir))
        {
            store.RunStarted("t.bad", runId);
            for (var i = 0; i < 3; i++) store.Step(runId, $"s{i}", TaskRunStatus.Succeeded);
        }

        File.AppendAllText(Path.Combine(dir, $"{runId}.jsonl"), "{\"Kind\":\"step\",\"StepId\":\"half");
        using var reader = new JsonlRunStore(dir);
        var report = reader.RebuildFromDisk();
        check(report.BadLines == 1 && reader.BadLines == 1, $"坏行被计数且不抛（bad={report.BadLines}）");
        reader.TryLoadLedger(runId, out var ledger, out _);
        check(ledger.DoneSteps == 3, $"坏行不影响其余步骤（{ledger.DoneSteps}）");
    }

    /// <summary>旧台账没有 taskId 键（当时借用 run.start 的 StepId 带任务名）：兜底必须命中。</summary>
    private static void OldFormatTaskId(Action<bool, string> check, string root)
    {
        var dir = Path.Combine(root, "old");
        Directory.CreateDirectory(dir);
        File.WriteAllLines(Path.Combine(dir, "old-run.jsonl"), new[]
        {
            Line("run.start", "old.task", "old-run", 1, null, T0),
            Line("step", "a", "old-run", 2, null, T0.AddSeconds(1)),
            Line("run.end", "", "old-run", 3, "boom", T0.AddSeconds(2)),
        });

        using var reader = new JsonlRunStore(dir);
        reader.TryLoadLedger("old-run", out var ledger, out var reason);
        check(reason is null && ledger.Record.TaskId == "old.task", $"旧格式 taskId 走 StepId 兜底（{ledger.Record.TaskId}）");
        check(ledger.HasEnd && ledger.Record.Status == TaskRunStatus.Failed && ledger.Record.Error == "boom", "旧格式收尾结论读回");
        check(ledger.DoneSteps == 1, $"旧格式步骤读回（{ledger.DoneSteps}）");
    }

    /// <summary>零步骤的运行（-rejected / -dirty 那两类）不该出现在「继续上次」里。</summary>
    private static void ZeroStepRunHidden(Action<bool, string> check, string root)
    {
        var dir = Path.Combine(root, "zero");
        using (var store = new JsonlRunStore(dir))
        {
            store.RunStarted("t.rejected", "run-zero");
            store.Step("run-zero", "guard", TaskRunStatus.Failed, "rejected");
            store.RunFinished("run-zero", TaskRunStatus.Failed, "rejected");
        }

        using var reader = new JsonlRunStore(dir);
        reader.RebuildFromDisk();
        check(reader.RecentRuns().Count == 0, "零步骤运行不进「可续」列表");
        reader.TryLoadLedger("run-zero", out var ledger, out _);
        check(ledger.DoneSteps == 0 && ledger.HasEnd, "但台账本身仍可读");
    }

    /// <summary>文件名过 Sanitize 是有损的：runId 只认行内值，否则会续错运行。</summary>
    private static void RunIdFromLine(Action<bool, string> check, string root)
    {
        var dir = Path.Combine(root, "named");
        Directory.CreateDirectory(dir);
        File.WriteAllLines(Path.Combine(dir, "wrong-name.jsonl"), new[]
        {
            Line("run.start", "t.named", "real:run/1", 1, null, T0),
            Line("step", "s0", "real:run/1", 2, null, T0.AddSeconds(1)),
            Line("step", "s1", "real:run/1", 2, null, T0.AddSeconds(2)),
        });

        using var reader = new JsonlRunStore(dir);
        reader.RebuildFromDisk();
        var recent = reader.RecentRuns();
        check(recent.Count == 1 && recent[0].Run.RunId == "real:run/1",
            $"runId 取行内值（{recent.FirstOrDefault()?.Run.RunId}）");
        check(recent.Count == 1 && recent[0].DoneSteps == 2, $"步数按行内 runId 归集（{recent.FirstOrDefault()?.DoneSteps}）");
    }

    /// <summary>续跑计划的五种拒绝与两条跳过规则。</summary>
    private static void PlanRules(Action<bool, string> check)
    {
        var steps = new[]
        {
            new StepCheckpoint("r1", "a1", TaskRunStatus.Succeeded, null, T0),
            new StepCheckpoint("r1", "w1", TaskRunStatus.Succeeded, null, T0.AddSeconds(1)),
            new StepCheckpoint("r1", "a2", TaskRunStatus.Failed, "boom", T0.AddSeconds(2)),
        };
        var ledger = new RunLedger(
            new RunRecord("t.seq", "r1", TaskRunStatus.Failed, "boom", T0, T0.AddSeconds(3)), steps, true);

        var seq = new TaskGraph("t.seq", "顺序", TaskCategory.Utility, new SequenceNode("root", new TaskNode[]
        {
            new ActionNode("a1", (_, _) => Task.FromResult(ActionResult.Success)),
            new WaitNode("w1", TimeSpan.FromMilliseconds(1)),
            new ActionNode("a2", (_, _) => Task.FromResult(ActionResult.Success)),
        }));

        var ok = ResumePlan.TryCreate(seq, ledger, out var plan, out var reason);
        check(ok && reason is null, $"顺序任务可续（{reason ?? "ok"}）");
        check(plan is not null && plan.CanSkip("a1") && plan.CanSkip("w1"), "已成功的动作/等待都跳过");
        check(plan is not null && !plan.CanSkip("a2"), "失败的步骤要重跑");
        check(plan?.DoneSteps == 2, $"跳过集合 2 步（{plan?.DoneSteps}）");
        check(plan?.ResumeFromRunId == "r1", "计划记住来源运行");

        var decision = new TaskGraph("t.seq", "判断", TaskCategory.Utility, new DecisionNode(
            "dec", _ => true, new ActionNode("then", (_, _) => Task.FromResult(ActionResult.Success))));
        ResumePlan.TryCreate(decision, ledger, out _, out var whyDecision);
        check(whyDecision == "resume-unsupported:dec", $"含判断节点的图整条不可续（{whyDecision}）");

        var parallel = new TaskGraph("t.seq", "并行", TaskCategory.Utility, new ParallelNode("par", new TaskNode[]
        {
            new ActionNode("p1", (_, _) => Task.FromResult(ActionResult.Success)),
        }));
        ResumePlan.TryCreate(parallel, ledger, out _, out var whyParallel);
        check(whyParallel == "resume-unsupported:par", $"含并行节点的图整条不可续（{whyParallel}）");

        var irreversible = new TaskGraph("t.seq", "不可逆", TaskCategory.Utility, seq.Root,
            new TaskOptions { HasIrreversibleSteps = true });
        var okIrr = ResumePlan.TryCreate(irreversible, ledger, out var irrPlan, out _);
        check(okIrr && irrPlan!.RedoIrreversible && !irrPlan.CanSkip("a1"), "不可逆图一律重跑（宁可浪费不可改错）");

        var other = new TaskGraph("t.other", "别的任务", TaskCategory.Utility, seq.Root);
        ResumePlan.TryCreate(other, ledger, out _, out var whyMismatch);
        check(whyMismatch == "resume-unavailable:task-mismatch", $"续错任务被拒（{whyMismatch}）");

        var doneLedger = new RunLedger(
            ledger.Record with { Status = TaskRunStatus.Succeeded, Error = null }, steps, true);
        ResumePlan.TryCreate(seq, doneLedger, out _, out var whyDone);
        check(whyDone == "resume-unavailable:already-succeeded", $"已成功的运行不用续（{whyDone}）");

        var emptyLedger = new RunLedger(ledger.Record, Array.Empty<StepCheckpoint>(), false);
        ResumePlan.TryCreate(seq, emptyLedger, out _, out var whyEmpty);
        check(whyEmpty == "resume-unavailable:no-checkpoints", $"没有检查点时明确拒绝（{whyEmpty}）");

        // 声明“不支持中间续跑”的实时任务：台账里照样有成功步骤，也一律拒绝（界面计划第十节第二条）。
        var notResumable = new TaskGraph("t.seq", "实时动作", TaskCategory.Realtime, seq.Root,
            new TaskOptions { Resume = ResumePolicy.NotResumable });
        ResumePlan.TryCreate(notResumable, ledger, out var blockedPlan, out var whyNotResumable);
        check(whyNotResumable == "resume-unavailable:not-resumable",
            $"声明不支持续跑的任务被拒（{whyNotResumable}）");
        check(blockedPlan is null, "被拒时不给出计划（不会有人在别处拿半份计划去跑）");
    }

    /// <summary>
    /// 续跑口径只有一处：注册表按模块声明判断“这个任务支不支持中间续跑”。
    /// 可续列表与 StartTask 的续跑守门都读它——两处口径分叉就等于又出现一个假承诺。
    /// </summary>
    private static void ResumePolicyGate(Action<bool, string> check)
    {
        var catalog = new TaskCatalog();
        catalog.Add(new FakeModule("t.default"));
        catalog.Add(new FakeModule("t.realtime", ResumePolicy.NotResumable));

        check(catalog.SupportsResume("t.default"), "没声明的任务默认可续");
        check(!catalog.SupportsResume("t.realtime"), "声明不支持续跑的任务不可续");
        check(!catalog.SupportsResume("t.unregistered"), "未注册的任务按不可续处理（宁可少列）");
        check(!catalog.SupportsResume(null), "空任务名按不可续处理");
    }

    /// <summary>只用来验注册表口径的假模块：建图永远返回一张空图。</summary>
    private sealed class FakeModule(string id, ResumePolicy resume = ResumePolicy.FromStart) : ITaskModule
    {
        public string Id => id;

        public string Name => id;

        public TaskCategory Category => TaskCategory.Utility;

        public ResumePolicy Resume => resume;

        public TaskGraph Build(TaskContext ctx, System.Text.Json.Nodes.JsonNode? args) => new(
            id, id, TaskCategory.Utility, new SequenceNode("root", Array.Empty<TaskNode>()));
    }

    /// <summary>run.end 之后句柄必须已经释放：一条龙会把 run 数放大 5–20 倍，堆着就是泄漏。</summary>
    private static void WriterClosedAfterEnd(Action<bool, string> check, string root)
    {
        var dir = Path.Combine(root, "closed");
        using var store = new JsonlRunStore(dir);
        store.RunStarted("t.close", "run-close");
        store.Step("run-close", "a", TaskRunStatus.Succeeded);
        store.RunFinished("run-close", TaskRunStatus.Succeeded);

        var path = store.RunFile("run-close");
        var exclusive = false;
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            exclusive = probe.Length > 0;
        }
        catch (IOException)
        {
            // 拿不到独占句柄就是还开着。
        }

        check(exclusive, "run.end 后句柄已释放（可独占打开）");
        check(File.ReadAllText(path).Contains("\"run.end\"", StringComparison.Ordinal), "run.end 已落盘");
    }

    /// <summary>不可逆步骤的任务开严格 fsync：写一行就得在盘上，不给重放留窗口。</summary>
    private static void StrictFsyncVisible(Action<bool, string> check, string root)
    {
        var dir = Path.Combine(root, "strict");
        using var store = new JsonlRunStore(dir);
        store.RunStarted("t.strict", "run-strict");
        store.SetStrictFsync("run-strict");
        store.Step("run-strict", "s1", TaskRunStatus.Succeeded);
        // 不 Dispose、不显式 Flush：这一行此刻就必须在盘上。
        var text = ReadShared(store.RunFile("run-strict"));
        check(text.Contains("s1", StringComparison.Ordinal), "严格 fsync 后单行立即可见");
    }

    /// <summary>写端还开着时读台账：必须用 FileShare.ReadWrite，否则连读者自己都开不起来。</summary>
    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string Line(string kind, string stepId, string runId, int status, string? detail, DateTimeOffset at)
        => $"{{\"Kind\":\"{kind}\",\"StepId\":\"{stepId}\",\"RunId\":\"{runId}\",\"Status\":{status},"
           + $"\"Detail\":{(detail is null ? "null" : $"\"{detail}\"")},\"At\":\"{at:O}\"}}";

    /// <summary>StartTask.chain 的解析：字符串/对象两种写法、空链与超长链必须明确拒绝。</summary>
    private static void ChainParser(Action<bool, string> check)
    {
        var ok = TaskChainParser.TryParse(
            System.Text.Json.Nodes.JsonNode.Parse("[\"capture.smoke\",{\"taskId\":\"capture.longrun\",\"args\":{\"failAtStep\":5}}]"),
            out var steps, out var error);
        check(ok && error is null && steps.Count == 2 && steps[0].TaskId == "capture.smoke",
            $"链解析：字符串与对象混写（{error ?? "ok"}）");
        check(steps.Count == 2 && steps[1].Args?["failAtStep"]?.ToString() == "5",
            "链解析：段参数被原样带下来（failAtStep=5）");

        var longChain = "[" + string.Join(",", Enumerable.Repeat("\"capture.smoke\"", TaskChainParser.MaxSteps + 1)) + "]";
        check(!TaskChainParser.TryParse(System.Text.Json.Nodes.JsonNode.Parse(longChain), out _, out var tooLong)
              && tooLong?.StartsWith("chain-too-long:", StringComparison.Ordinal) == true,
            $"链超过 {TaskChainParser.MaxSteps} 段被拒绝（{tooLong}）");
        check(!TaskChainParser.TryParse(System.Text.Json.Nodes.JsonNode.Parse("[]"), out _, out var empty) && empty == "chain-empty",
            $"空链被拒绝（{empty}）");
        check(TaskChainParser.TryParse(null, out var none, out _) && none.Count == 0,
            "不带 chain 时按空链处理（单任务路径不变）");
    }
}
