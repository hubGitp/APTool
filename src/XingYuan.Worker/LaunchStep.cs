using XingYuan.Core.Logging;
using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;

namespace XingYuan.Worker;

/// <summary>
/// 每段的「建图 + 续跑计划」这两件纯计算，从 <see cref="TaskLauncher"/> 里搬出来（1-3）：
/// 启动器只该管状态字、所有权代次和线程收尾；这两件事都是“给定输入算出结果”，
/// 搬走后启动器守得住 430 行红线，而调用顺序一行没变。
/// </summary>
internal static class LaunchStep
{
    /// <summary>
    /// 建图 + 任务级参数覆盖。每段都重走一遍：<see cref="TaskContext"/> 被节点闭包捕获，
    /// 复用上一段的 ctx 会让这一段的台账、跳过集合、日志全落进上一段（1-3 方案 §2.4）。
    /// </summary>
    public static bool TryBuild(
        TaskCatalog catalog,
        AgentLog log,
        TaskChainStep step,
        TaskContext ctx,
        out TaskGraph graph,
        out string? error)
    {
        graph = null!;
        error = null;
        try
        {
            if (!catalog.TryBuild(step.TaskId, ctx, step.Args, out graph))
            {
                // Contains 已经拦过一遍，这里只兜“建图瞬间注册表变了”的意外，绝不再退回某个默认任务。
                error = $"unknown-task:{step.TaskId}";
                return false;
            }
        }
        catch (Exception ex)
        {
            log.Error($"任务建图异常（{step.TaskId}）：{ex}");
            error = $"task-build-failed:{ex.Message}";
            return false;
        }

        // 任务级中断等待上限：StartTask 传 maxInterruptionMs 就覆盖图里的默认 120s。
        // 夹在 0..1h：0 表示“一中断就失败”（可用性更高的业务任务用），1h 是给过场卡加载的兜底上界。
        if (step.Args?["maxInterruptionMs"] is { } node
            && int.TryParse(node.ToString(), out var interruptionMs))
        {
            var clamped = Math.Clamp(interruptionMs, 0, (int)TimeSpan.FromHours(1).TotalMilliseconds);
            graph = graph with
            {
                Options = (graph.Options ?? new TaskOptions()) with
                {
                    MaxInterruptionWait = TimeSpan.FromMilliseconds(clamped),
                },
            };
            log.Info($"中断等待上限：{clamped}ms");
        }

        return true;
    }

    /// <summary>
    /// 续跑校验里不依赖建图的那一半：台账在磁盘上、读得出来。放在建采集之前跑，
    /// 这样「续的台账根本不存在」不会先换掉已经空闲的帧源（P1-01）。
    /// </summary>
    public static bool TryLoadResumeLedger(
        IRunLedgerStore rawStore,
        string resumeFrom,
        out RunLedger? ledger,
        out string? error)
    {
        ledger = null;
        error = null;
        if (!rawStore.TryLoadLedger(resumeFrom, out var loaded, out var why))
        {
            error = $"resume-unavailable:{why}";
            return false;
        }

        ledger = loaded;
        return true;
    }

    /// <summary>校验一次续跑的后半段：图里没有判断/并行节点，才算得出可续计划。</summary>
    public static bool TryPlanResume(
        TaskGraph graph,
        RunLedger ledger,
        out ResumePlan? plan,
        out string? error)
    {
        plan = null;
        error = null;
        return ResumePlan.TryCreate(graph, ledger, out plan, out error);
    }
}
