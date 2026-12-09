using XingYuan.Core.Logging;
using XingYuan.Core.Tasks;

namespace XingYuan.Worker;

/// <summary>
/// 一条龙的串行执行与段级失败策略。
/// </summary>
/// <remarks>
/// 只负责“下一段还要不要跑”和进度记账：每段的建图、台账、采集全部由启动器的委托完成——
/// 链不该知道采集与输入的细节，启动器也不必把 8 个依赖再摊开一次。
/// 整条链共用一次状态字迁移与一个所有权代次：中段不能让 running 掉回 idle，
/// 否则 App 的“停止”按钮会在链中途闪一下（1-3 方案 §2.5）。
/// </remarks>
internal sealed class TaskChainRunner
{
    private readonly AgentLog _log;

    public TaskChainRunner(AgentLog log) => _log = log;

    /// <summary>当前/最近一条链的进度，供状态查询读取。字段写，不经运行收尾的提交块。</summary>
    public ChainProgress? Current { get; private set; }

    public async Task<ChainResult> RunAsync(
        IReadOnlyList<TaskChainStep> steps,
        ChainFailPolicy onFail,
        Func<TaskChainStep, int, CancellationToken, Task<TaskOutcome>> runStep,
        CancellationToken ct)
    {
        var results = new List<ChainStepResult>(steps.Count);
        var partial = 0;
        Current = new ChainProgress(0, steps.Count, ChainStatus.Running, null);

        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (ct.IsCancellationRequested)
            {
                return Canceled(results, i, steps.Count);
            }

            Current = new ChainProgress(i + 1, steps.Count, ChainStatus.Running, null);
            _log.Info($"chain {i + 1}/{steps.Count} start {step.TaskId}");

            TaskOutcome outcome;
            try
            {
                outcome = await runStep(step, i, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 链的取消原因在这里落地：运行收尾会因为所有权代次失效而不写状态字，
                // 只有进度字段是“谁取消谁负责”，必须在这一层记。
                return Canceled(results, i, steps.Count);
            }
            catch (Exception ex)
            {
                // 单段抛异常不能让整条链断在半路且状态停在 running：按“这段失败”处理。
                _log.Error($"chain {i + 1}/{steps.Count} {step.TaskId} 异常：{ex}");
                outcome = new TaskOutcome(string.Empty, step.TaskId, TaskRunStatus.Failed, $"exception:{ex.GetType().Name}", TimeSpan.Zero);
            }

            results.Add(new ChainStepResult(i, step.TaskId, outcome.RunId, outcome.Status, outcome.Reason, outcome.Elapsed));
            _log.Info($"chain {i + 1}/{steps.Count} {step.TaskId} → {outcome.Status} {outcome.Reason}");

            if (outcome.Status == TaskRunStatus.Succeeded) continue;

            if (outcome.Status == TaskRunStatus.Canceled)
            {
                return Canceled(results, i, steps.Count);
            }

            var why = outcome.Reason ?? outcome.Status.ToString().ToLowerInvariant();
            if (onFail == ChainFailPolicy.Stop)
            {
                // 停下的原因带段名：日志里一眼能看出是“第几段哪一步”坏的，而不是只有一句 failed。
                var reason = $"chain:{step.TaskId}:{why}";
                Current = new ChainProgress(i + 1, steps.Count, ChainStatus.Failed, reason);
                _log.Warn($"chain 停止于第 {i + 1}/{steps.Count} 段（onFail=stop）：{reason}");
                return new ChainResult(ChainStatus.Failed, results, reason);
            }

            partial++;
            _log.Warn($"chain 第 {i + 1}/{steps.Count} 段失败（{why}），onFail=continue 继续下一段");
        }

        var lastReason = partial > 0 ? $"partial:{partial}" : null;
        Current = new ChainProgress(steps.Count, steps.Count, ChainStatus.Succeeded, lastReason);
        _log.Info($"chain 完成：{steps.Count} 段{(lastReason is null ? string.Empty : $"，{lastReason}")}");
        return new ChainResult(ChainStatus.Succeeded, results, lastReason);
    }

    private ChainResult Canceled(List<ChainStepResult> results, int index, int length)
    {
        // 进度统一按 1 起算（与 Running 分支一致）：0/3 那种“还没开始”的读数会让 App 显示成链 0/3。
        Current = new ChainProgress(Math.Min(index + 1, length), length, ChainStatus.Canceled, "canceled");
        _log.Info($"chain 已取消（第 {index + 1}/{length} 段）");
        return new ChainResult(ChainStatus.Canceled, results, "canceled");
    }
}
