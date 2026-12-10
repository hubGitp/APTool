using XingYuan.Core.Capture;
using XingYuan.Core.Input;
using XingYuan.Core.Logging;
using XingYuan.Core.Storage;

namespace XingYuan.Core.Tasks;

public enum TaskRunStatus
{
    Pending = 0,
    Running = 1,
    Succeeded = 2,
    Failed = 3,
    Canceled = 4,
}

public enum TaskCategory
{
    /// <summary>实时辅助：拾取、跳过对话、战斗模板，随画面变化触发。</summary>
    Realtime = 0,
    /// <summary>独立任务：刷副本、家园、传送，单次执行。</summary>
    OneTime = 1,
    /// <summary>一条龙：多个独立任务按顺序串起来。</summary>
    OneDragon = 2,
    /// <summary>地图/路线编辑等不驱动游戏的功能。</summary>
    Utility = 3,
}

public readonly record struct ActionResult(bool Ok, string? Reason = null, bool NeedsRecovery = false)
{
    public static readonly ActionResult Success = new(true);
    public static ActionResult Fail(string reason, bool needsRecovery = false) => new(false, reason, needsRecovery);
}

/// <summary>
/// 任务图节点。四种节点（动作 / 判断 / 顺序 / 并行）足够覆盖日常、家园、路线与战斗；
/// 不做通用行为树，也不做“一个任务一个巨型 async 方法”。
/// </summary>
public abstract record TaskNode(string Id);

public sealed record ActionNode(
    string Id,
    Func<TaskContext, CancellationToken, Task<ActionResult>> Body,
    int MaxAttempts = 1,
    TimeSpan? Timeout = null) : TaskNode(Id);

public sealed record DecisionNode(
    string Id,
    Func<TaskContext, bool> Predicate,
    TaskNode Then,
    TaskNode? Else = null) : TaskNode(Id);

public sealed record SequenceNode(string Id, IReadOnlyList<TaskNode> Children) : TaskNode(Id);

public sealed record ParallelNode(string Id, IReadOnlyList<TaskNode> Children, bool FailFast = true) : TaskNode(Id);

public sealed record WaitNode(string Id, TimeSpan Duration) : TaskNode(Id);

public sealed record TaskOptions
{
    /// <summary>不可逆步骤（提交订单、出售、传送、消耗体力）恢复前必须重新核对画面。</summary>
    public bool HasIrreversibleSteps { get; init; }

    /// <summary>
    /// 失败后续跑策略。之前这里有个 `ResumeFromCheckpoint=true` 的空承诺：选项存在但没有任何实现，
    /// 调用方以为断点续跑可用，实际每次都是从头跑（评审 P2-1）。现在只声明“从哪一步续”。
    /// </summary>
    public ResumePolicy Resume { get; init; } = ResumePolicy.FromStart;

    public TimeSpan DefaultStepTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 中断等待上限（窗口最小化 / 失焦 / 采集故障时任务“等回来”的最长时限）。
    /// 默认 120s：挂机时“切出去回个消息”的合理上界；超时才判任务失败，理由写 <c>interrupted:&lt;原因&gt;</c>。
    /// 暂停（<c>PauseToken</c>）不设上限——那是用户主动要求的等待，与这里的环境故障不是一回事。
    /// </summary>
    public TimeSpan MaxInterruptionWait { get; init; } = TimeSpan.FromSeconds(120);
}

public enum ResumePolicy
{
    /// <summary>从头重跑（默认）。</summary>
    FromStart = 0,
    /// <summary>
    /// 续跑意向：调用方声明“我想从检查点续”，实际怎么续由 StartTask 的 resumeFrom 决定（1-3）。
    /// 没有 resumeFrom 时运行器明确拒绝（resume-no-checkpoint），绝不静默从头跑。
    /// </summary>
    FromLastCheckpoint = 1,

    /// <summary>
    /// 明确声明“不支持中间续跑”（实时动作：拾取、剧情跳过）。与默认的 <see cref="FromStart"/> 不同——
    /// 默认值只表示“没声明”，带 resumeFrom 仍然能续；这个值是硬拒绝：续跑请求一律回
    /// <c>resume-unavailable:not-resumable</c>，可续列表也不列它（界面计划第十节第二条）。
    /// </summary>
    NotResumable = 2,
}

public sealed record TaskGraph(
    string Id,
    string Name,
    TaskCategory Category,
    TaskNode Root,
    TaskOptions? Options = null);
