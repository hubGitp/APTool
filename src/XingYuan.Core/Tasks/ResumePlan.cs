using XingYuan.Core.Storage;

namespace XingYuan.Core.Tasks;

/// <summary>
/// 一次续跑的计划：把上次运行里“已经成功”的步骤收成扁平集合，运行器在节点边界按 id 跳过。
/// </summary>
/// <remarks>
/// 只覆盖 <see cref="ActionNode"/> / <see cref="WaitNode"/>：判断与并行的分支取决于运行时画面，
/// 重放“当时走了哪一支”必然走错，所以含这两类节点的图整条判不可续（1-3 方案 §2.3 的取舍）。
/// </remarks>
public sealed class ResumePlan
{
    private readonly HashSet<string> _done;

    private ResumePlan(string resumeFromRunId, string taskId, HashSet<string> done, bool redoIrreversible)
    {
        ResumeFromRunId = resumeFromRunId;
        TaskId = taskId;
        _done = done;
        RedoIrreversible = redoIrreversible;
    }

    /// <summary>被续的那次运行。</summary>
    public string ResumeFromRunId { get; }

    public string TaskId { get; }

    /// <summary>上次已成功完成的步骤 id（未按图过滤，只用于显示与日志）。</summary>
    public IReadOnlyCollection<string> SkippedIds => _done;

    public int DoneSteps => _done.Count;

    /// <summary>
    /// 图里声明了不可逆步骤（出售 / 传送 / 消耗体力）：一律不跳过，宁可重跑。
    /// 这些步骤重跑一遍最多是浪费，跳过错了是真的改不回来。
    /// </summary>
    public bool RedoIrreversible { get; }

    /// <summary>本次是否跳过该步骤。不可逆图恒为 false。</summary>
    public bool CanSkip(string stepId) => !RedoIrreversible && _done.Contains(stepId);

    /// <summary>
    /// 判断一次运行能不能续，并给出跳过集合。失败原因一律带前缀，直接回给调用方当 <c>lastReason</c>。
    /// </summary>
    public static bool TryCreate(TaskGraph graph, RunLedger ledger, out ResumePlan? plan, out string? reason)
    {
        plan = null;
        reason = null;

        if (graph.Options?.Resume == ResumePolicy.NotResumable)
        {
            // 实时动作（拾取 / 剧情跳过）明确不支持中间续跑：半途续上会对着已经变了的画面继续点。
            // 放在最前面拒绝，理由也最具体——别让用户以为是台账坏了。
            reason = "resume-unavailable:not-resumable";
            return false;
        }

        if (ledger.Record.TaskId != graph.Id)
        {
            // 任务名对不上就是续错任务：宁可拒绝，也不能拿别的任务的步骤去跳过。
            reason = "resume-unavailable:task-mismatch";
            return false;
        }

        if (FindUnsupported(graph.Root) is { } node)
        {
            reason = $"resume-unsupported:{node.Id}";
            return false;
        }

        if (ledger.HasEnd && ledger.Record.Status == TaskRunStatus.Succeeded)
        {
            reason = "resume-unavailable:already-succeeded";
            return false;
        }

        var done = ledger.Steps
            .Where(s => s.Status == TaskRunStatus.Succeeded)
            .Select(s => s.StepId)
            .ToHashSet(StringComparer.Ordinal);

        if (done.Count == 0)
        {
            reason = "resume-unavailable:no-checkpoints";
            return false;
        }

        var redoIrreversible = graph.Options?.HasIrreversibleSteps == true;
        plan = new ResumePlan(ledger.Record.RunId, graph.Id, done, redoIrreversible);
        return true;
    }

    /// <summary>找出让整张图不可续的节点（判断 / 并行）。深度优先，返回第一个。</summary>
    public static TaskNode? FindUnsupported(TaskNode node) => node switch
    {
        DecisionNode or ParallelNode => node,
        SequenceNode seq => seq.Children.Select(FindUnsupported).FirstOrDefault(n => n is not null),
        _ => null,
    };
}
