using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;

namespace XingYuan.Core.Tasks;

/// <summary>
/// 中断等待的公共管道：等开闸（含预算与同原因轮数上限）、等新鲜帧、判断哪些守门原因可恢复。
///
/// 从 <see cref="TaskRunner"/> 抽出来（评审 1-2 第三轮）：那个文件在 1-2 之前已经 333 行，
/// 加完闸门接线后到 502 行——过了“单文件 500 行”的告警线。这些逻辑与“怎么执行任务图”无关，
/// 只是等待策略，单独一处更好读也更好测。
/// </summary>
internal static class InterruptionWait
{
    /// <summary>同一个守门原因连续空转的上限。环境看着回来了、画面却还不对时，别耗到总上限。</summary>
    internal const int MaxSameReasonCycles = 5;

    /// <summary>单个动作允许的总中断轮数。远超 8 小时挂机里可能出现的切窗次数。</summary>
    internal const int MaxCycles = 100;

    /// <summary>守门拒发的原因里，哪些属于“环境坏了、等回来就能继续”。</summary>
    internal static bool IsRecoverable(string? reason)
        => reason is "not-foreground" or "geometry-changed" or "window-gone";

    /// <summary>
    /// 等一帧新鲜的：暂停恢复、中断恢复之后都必须先看一眼真画面再动手，
    /// 否则第一步就是用中断前那张旧图做判断（0-2 实测就是“resume 后立刻 no-frame 失败”）。
    /// 返回 false 表示 1.5s 内没等到——调用方据此**继续等**，而不是拿旧图去动作。
    /// </summary>
    internal static async Task<bool> TryWaitFreshFrameAsync(TaskContext ctx, CancellationToken ct)
    {
        var deadline = Clock.NowTicks() + Clock.MsToTicks(1500);
        while (Clock.NowTicks() < deadline)
        {
            if (ctx.Frames.TryGetLatest(out var probe))
            {
                // “能不能用”与 TryFrame 同一口径（FrameConfirm.UsableMs），不再看帧龄：
                // 静止画面上帧龄一直涨，旧判据会把“画面明明还在”当成“还没等到”，恢复后白白多空转几轮。
                var usable = ctx.Frames.FrameConfirmAgeMs <= FrameConfirm.UsableMs;
                probe.Dispose();
                if (usable) return true;
            }

            await Task.Delay(50, ct).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>
    /// 等中断恢复，并把这次等待记进「本次运行累计中断时长」。
    /// 累计超预算就当作超时：单次上限 × 动作重试次数 × 节点数是可以叠加到几天几夜的，
    /// 而挂机承诺的是“等回来继续”，不是“永远等下去”。预算 = max(10 分钟, 单次上限×3)。
    ///
    /// 记账按闸门代次去重（评审 1-2 第 S5 条）：<see cref="ParallelNode"/> 的所有分支共享同一个
    /// <see cref="TaskContext"/> 与同一个闸门，各自等的是**同一段墙钟时间**；若每个分支都加一遍，
    /// 2–4 个分支就会把预算消耗放大 2–4 倍，“累计中断”和预算语义对不上。
    /// </summary>
    internal static async Task<InterruptionOutcome> WaitAsync(
        TaskContext ctx, InterruptionGate gate, TaskOptions options, CancellationToken ct)
    {
        var generation = gate.Generation;
        var started = Clock.NowTicks();
        var outcome = await gate.WaitAsync(options.MaxInterruptionWait, ct).ConfigureAwait(false);
        ctx.AddInterrupted(generation, TimeSpan.FromMilliseconds(Clock.TicksToMs(Clock.NowTicks() - started)));

        if (outcome == InterruptionOutcome.TimedOut) return outcome;

        var budget = Budget(options);
        if (ctx.InterruptedTotal <= budget) return outcome;

        ctx.Log.Warn($"本次运行累计中断 {ctx.InterruptedTotal.TotalSeconds:F0}s 已超预算 {budget.TotalSeconds:F0}s，按超时收场");
        return InterruptionOutcome.TimedOut;
    }

    /// <summary>一次运行允许累计中断多久：单次上限的 3 倍，且不少于 10 分钟。</summary>
    internal static TimeSpan Budget(TaskOptions options)
        => TimeSpan.FromTicks(Math.Max(options.MaxInterruptionWait.Ticks * 3, TimeSpan.FromMinutes(10).Ticks));
}
