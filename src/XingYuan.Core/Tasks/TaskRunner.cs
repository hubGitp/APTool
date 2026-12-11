using XingYuan.Core.Capture;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Input;
using XingYuan.Core.Logging;
using XingYuan.Core.Storage;
using XingYuan.Core.Vision;

namespace XingYuan.Core.Tasks;

/// <summary>位置快照：由定位器（C# 定位模块）提供，任务与导航共用。</summary>
public readonly record struct PositionSnapshot(
    double WorldX,
    double WorldZ,
    double FacingDegrees,
    string Scene,
    double Confidence,
    long TimestampTicks)
{
    public string? MapId { get; init; }
    public bool FacingAvailable { get; init; }

    public static readonly PositionSnapshot Unknown = new(0, 0, 0, "unknown", 0, 0);

    public bool IsFresh(long nowTicks, double maxAgeMs = 300)
        => TimestampTicks != 0 && Clock.TicksToMs(nowTicks - TimestampTicks) <= maxAgeMs;

    public bool IsReliable => Confidence >= 0.6 && Scene != "unknown";
}

/// <summary>
/// 任务上下文：一次运行里所有能力都从这里拿，禁止任务自己去 new 采集/输入。
/// </summary>
public sealed partial class TaskContext
{
    public TaskContext(
        string runId,
        IFrameSource frames,
        InputArbiter input,
        IRunStore store,
        AgentLog log,
        Func<PositionSnapshot> positionProvider,
        PauseToken? pause = null,
        InterruptionGate? interruption = null,
        Func<SceneObservation?>? observation = null,
        ResumePlan? resume = null,
        string? dataDirectory = null)
    {
        RunId = runId;
        Frames = frames;
        Input = input;
        Store = store;
        Log = log;
        PositionProvider = positionProvider;
        Pause = pause ?? new PauseToken();
        Interruption = interruption;
        ObservationProvider = observation;
        Resume = resume;
        DataDirectory = dataDirectory;
    }

    public string RunId { get; }
    public IFrameSource Frames { get; }
    public InputArbiter Input { get; }
    public IRunStore Store { get; }
    public AgentLog Log { get; }
    public Func<PositionSnapshot> PositionProvider { get; }
    public string? DataDirectory { get; }

    /// <summary>任务级暂停闸门：Pause 后节点不再开新的一步，Resume 从当前节点继续。</summary>
    public PauseToken Pause { get; }

    /// <summary>
    /// 中断闸门（窗口最小化 / 失焦 / 采集故障）。为空时行为与 1-2 之前完全一致：
    /// 动作拿不到新鲜帧或守门拒发就直接失败。非空时改为在节点边界等住，等太久才失败。
    /// </summary>
    public InterruptionGate? Interruption { get; }

    /// <summary>
    /// 最新场景结论（由 Worker 的观察会话提供，CPU 合成帧或没加载锚点时为空）。
    /// 任务用它判断“回来以后我还在不在期望的页面”，而不是自己再算一遍识别。
    /// </summary>
    public SceneObservation? Observation => ObservationProvider?.Invoke();

    public Func<SceneObservation?>? ObservationProvider { get; }

    /// <summary>续跑计划（StartTask.resumeFrom 校验通过后挂上）；为空表示从头跑。</summary>
    public ResumePlan? Resume { get; }
    public string? ResumedFromRunId => Resume?.ResumeFromRunId;

    private readonly object _interruptLock = new();
    private long _interruptedTicks;
    private int _lastInterruptGeneration = -1;

    /// <summary>
    /// 本次运行累计的中断等待时长。
    /// 环境反复抖动时不能靠“每个动作各等 N 次”把任务吊几天：8 小时挂机的语义是“等回来”，不是“永远等”。
    /// </summary>
    public TimeSpan InterruptedTotal => TimeSpan.FromTicks(Interlocked.Read(ref _interruptedTicks));

    /// <summary>
    /// 按闸门代次去重后累加：<c>ParallelNode</c> 的多个分支共享同一个上下文与同一个闸门，
    /// 它们等的是同一段墙钟时间，各自加一遍会把预算放大 2–4 倍（评审 1-2 第 S5 条）。
    /// </summary>
    internal void AddInterrupted(int generation, TimeSpan span)
    {
        lock (_interruptLock)
        {
            if (generation == _lastInterruptGeneration) return;
            _lastInterruptGeneration = generation;
        }

        Interlocked.Add(ref _interruptedTicks, span.Ticks);
    }

    public PositionSnapshot Position => PositionProvider();

    /// <summary>
    /// 要位置的任务一律用这个，别直接读 <see cref="Position"/>.WorldX：定位器还没接（1-8）时
    /// 提供者返回 <see cref="PositionSnapshot.Unknown"/>，直接读会静默拿到 0 并当成真实坐标用。
    /// </summary>
    public bool TryPosition(out PositionSnapshot snapshot)
    {
        snapshot = PositionProvider();
        return snapshot.IsReliable;
    }

    /// <summary>本次运行持有的输入租约；由 TaskRunner 挂载，任务只准通过它发输入。</summary>
    public InputLease? InputLease { get; private set; }

    internal void AttachLease(InputLease? lease) => InputLease = lease;

    /// <summary>取一帧并把 ROI 换算好；拿不到帧时返回 null（任务必须把它当“暂停”而不是失败）。</summary>
    public FrameContext? TryFrame(long staleMs = (long)FrameConfirm.UsableMs)
    {
        if (!Frames.TryGetLatest(out var lease)) return null;
        // 新鲜度看“确认龄”而不是内容帧龄：WGC 只在画面变化时出帧，静止画面上帧龄会一直涨，
        // 但采集线程会持续确认“手里这帧就是现在”（FrameConfirm 心跳）。采集真断了就没有确认，
        // 这里照旧返回 null（任务把它当暂停，不当作“可以瞎点”）。
        if (Frames.FrameConfirmAgeMs > staleMs)
        {
            lease.Dispose();
            return null;
        }

        return new FrameContext(lease);
    }

    /// <summary>
    /// 在“帧内像素坐标”上点一下。内部统一走 Coordinates 换算成屏幕坐标，
    /// 任务代码不允许自己拿客户区坐标直接 Click（否则窗口不在 (0,0) 就偏）。
    /// </summary>
    public bool ClickFramePixel(double px, double py, InputButton button = InputButton.Left)
    {
        using var frame = TryFrame();
        if (frame is null || InputLease is null) return false;

        return ClickOnFrame(frame.Lease.Meta, px, py, button);
    }

    /// <summary>
    /// 在帧内像素坐标上从 A 拖到 B（地图平移/拖拽）。两个端点都先过 <see cref="Coordinates.FrameToScreen(FrameMeta, double, double)"/>，
    /// 中间每一步由 <see cref="InputLease.Drag"/> 守门并保证抬键。取消时抛 <see cref="OperationCanceledException"/>，鼠标键已抬起。
    /// </summary>
    public bool DragFramePixel(
        double x1, double y1, double x2, double y2,
        int steps = 8, int stepDelayMs = 16, CancellationToken ct = default)
    {
        using var frame = TryFrame();
        if (frame is null || InputLease is null) return false;

        return DragOnFrame(frame.Lease.Meta, x1, y1, x2, y2, steps, stepDelayMs, ct);
    }

    /// <summary>在帧内像素坐标上滚轮（地图缩放）；先移到目标点再滚，滚完不动鼠标。</summary>
    public bool ScrollFramePixel(double px, double py, int clicks)
    {
        using var frame = TryFrame();
        if (frame is null || InputLease is null) return false;

        var screen = Coordinates.FrameToScreen(frame.Lease.Meta, px, py);
        InputLease.Backend.MouseMove((int)Math.Round(screen.X), (int)Math.Round(screen.Y));
        InputLease.Scroll(clicks);
        return true;
    }

    /// <summary>按键（虚拟键码）。任务代码里不许出现魔数，一律走 <see cref="Keys"/>。</summary>
    public bool KeyPress(int virtualKey, int holdMs = 30)
    {
        if (InputLease is null) return false;
        InputLease.KeyPress(virtualKey, holdMs);
        return true;
    }

    public void ReportStep(string stepId, TaskRunStatus status, string? detail = null)
        => Store.Step(RunId, stepId, status, detail);

    public bool Checkpoint(string stepId, string? detail = null)
    {
        Store.Step(RunId, stepId, TaskRunStatus.Succeeded, detail);
        return true;
    }
}

public sealed record TaskOutcome(string RunId, string TaskId, TaskRunStatus Status, string? Reason, TimeSpan Elapsed);

/// <summary>
/// 任务运行器：加锁防并发、贯穿取消、每步写检查点、失败保留原因。
/// 不做重试风暴：动作重试次数由节点声明，失败后由调度器决定是“换任务”还是“停”。
/// </summary>
public sealed class TaskRunner
{
    private readonly AgentLog _log;
    private readonly SemaphoreSlim _runGate = new(1, 1);

    public TaskRunner(AgentLog log)
    {
        _log = log;
    }

    public bool IsBusy => _runGate.CurrentCount == 0;

    public async Task<TaskOutcome> RunAsync(TaskGraph graph, TaskContext ctx, CancellationToken ct)
    {
        if (!await _runGate.WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false))
        {
            return new TaskOutcome(ctx.RunId, graph.Id, TaskRunStatus.Canceled, "另一个任务正在运行", TimeSpan.Zero);
        }

        var started = DateTime.UtcNow;
        var inputLease = ctx.Input.Acquire(graph.Id, TimeSpan.FromSeconds(5));
        if (inputLease is null)
        {
            _runGate.Release();
            ctx.Log.Warn($"task {graph.Id} 被拒：输入租约被占用");
            return new TaskOutcome(ctx.RunId, graph.Id, TaskRunStatus.Canceled, "input-busy", TimeSpan.Zero);
        }

        ctx.AttachLease(inputLease);

        try
        {
            ctx.Store.RunStarted(graph.Id, ctx.RunId);
            ctx.Log.Info($"task start {graph.Id} run={ctx.RunId}");
            var options = graph.Options ?? new TaskOptions();

            // 续跑：启动器已校验过 resumeFrom，这里只记账。
            if (ctx.Resume is { } plan)
            {
                ctx.Log.Info($"task {graph.Id} 续跑 from={plan.ResumeFromRunId} 已跳过 {plan.DoneSteps} 步{(plan.RedoIrreversible ? "（不可逆图：全部重跑）" : string.Empty)}");
            }

            // 声明了 FromLastCheckpoint 却没拿到计划（没带 resumeFrom / 校验没过）必须显式拒绝：
            // 静默从头跑会让调用方以为断点续跑生效了（评审 P2-1 的原意，1-3 保留）。
            if (options.Resume == ResumePolicy.FromLastCheckpoint && ctx.Resume is null)
            {
                ctx.Store.RunFinished(ctx.RunId, TaskRunStatus.Failed, "resume-no-checkpoint");
                _log.Error($"task {graph.Id} 请求 FromLastCheckpoint 但没有可续的检查点，已拒绝");
                return new TaskOutcome(ctx.RunId, graph.Id, TaskRunStatus.Failed, "resume-no-checkpoint", TimeSpan.Zero);
            }

            // 原来这里只写一句“先等一帧再执行”的日志，实际没有等——任务开跑瞬间帧池还是空的，
            // 第一步的 TryFrame 必然返回 null，整个任务 0.0s 就判失败（长跑任务实测踩到）。
            var firstFrameDeadline = Clock.NowTicks() + Clock.MsToTicks(3000);
            var gotFirstFrame = false;
            while (Clock.NowTicks() < firstFrameDeadline)
            {
                if (ctx.Frames.TryGetLatest(out var firstLease))
                {
                    // 必须要求“新鲜”：上一轮采集停掉后池里那帧还在，只看存在就会立刻通过，
                    // 接着第一步的 400ms 新鲜度校验又把它拒掉——任务 0.0s 失败（二次连接实测踩到）。
                    // 口径与 TryFrame 一致，看“确认龄”而不是内容帧龄：任务起在静止页（剧情页停住、
                    // 拾取列表不动）时内容帧龄一直在涨，只判它就会 3 秒 no-first-frame 失败，
                    // 而画面其实看得见——链的第 2 段起正是这种情况（M2 收口）。
                    var fresh = ctx.Frames.FrameConfirmAgeMs <= 300;
                    firstLease.Dispose();
                    if (fresh)
                    {
                        gotFirstFrame = true;
                        break;
                    }
                }

                await Task.Delay(50, ct).ConfigureAwait(false);
            }

            if (!gotFirstFrame)
            {
                // 3 秒都没首帧：采集有问题，早失败比让第一步莫名其妙地失败更好排查。
                ctx.Store.RunFinished(ctx.RunId, TaskRunStatus.Failed, "no-first-frame");
                ctx.Log.Error($"task {graph.Id} 3s 内没有首帧，判定采集不可用");
                return new TaskOutcome(ctx.RunId, graph.Id, TaskRunStatus.Failed, "no-first-frame", DateTime.UtcNow - started);
            }

            var result = await ExecuteAsync(graph.Root, ctx, options, ct).ConfigureAwait(false);
            var status = result.Ok ? TaskRunStatus.Succeeded : ct.IsCancellationRequested ? TaskRunStatus.Canceled : TaskRunStatus.Failed;
            var elapsed = DateTime.UtcNow - started;
            ctx.Store.RunFinished(ctx.RunId, status, result.Reason);
            ctx.Log.Info($"task {status} {graph.Id} {elapsed.TotalSeconds:F1}s {result.Reason}");
            return new TaskOutcome(ctx.RunId, graph.Id, status, result.Reason, elapsed);
        }
        catch (OperationCanceledException)
        {
            ctx.Store.RunFinished(ctx.RunId, TaskRunStatus.Canceled, "cancelled");
            return new TaskOutcome(ctx.RunId, graph.Id, TaskRunStatus.Canceled, "cancelled", DateTime.UtcNow - started);
        }
        catch (Exception ex)
        {
            ctx.Store.RunFinished(ctx.RunId, TaskRunStatus.Failed, ex.GetType().Name);
            ctx.Log.Error($"task crashed {graph.Id}: {ex.Message}");
            return new TaskOutcome(ctx.RunId, graph.Id, TaskRunStatus.Failed, ex.Message, DateTime.UtcNow - started);
        }
        finally
        {
            ctx.AttachLease(null);
            inputLease.Dispose(); // 内部会 ReleaseAll，异常路径也不会把键按住
            _runGate.Release();
        }
    }

    private async Task<ActionResult> ExecuteAsync(TaskNode node, TaskContext ctx, TaskOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // 暂停只在节点边界生效：半个动作被打断会让输入状态不可知（按下的键谁负责抬？）。
        if (ctx.Pause.IsPaused)
        {
            ctx.Log.Info($"step {node.Id} 暂停中，等待 Resume");
            await ctx.Pause.WaitIfPausedAsync(ct).ConfigureAwait(false);

            // 暂停期间采集也停了，池里那帧已经过期。恢复后必须等一帧新的再动，
            // 否则第一步就是用旧画面做判断（实测就是“resume 后立刻 no-frame 失败”）。
            await InterruptionWait.TryWaitFreshFrameAsync(ctx, ct).ConfigureAwait(false);
        }

        // 中断闸门与暂停用同一个位置（节点边界），但语义不同：
        // 暂停是用户要求、等到天荒地老；中断是环境故障、等超过上限就让任务以可恢复的失败收场。
        // 这里是一个循环：开闸之后如果还是拿不到新鲜帧（静止画面 / 采集刚恢复），就重新关闸继续等，
        // 而不是让动作带着一张旧图去失败——否则“等回来”会在最后一步功亏一篑（评审 1-2 第 M2 条）。
        while (ctx.Interruption is { IsClosed: true } gate)
        {
            var reason = gate.Reason;
            ctx.Log.Info($"step {node.Id} 中断等待：{reason}（不发输入，等环境回来）");
            ctx.ReportStep(node.Id, TaskRunStatus.Running, $"interrupted:{reason}");
            var outcome = await InterruptionWait.WaitAsync(ctx, gate, options, ct).ConfigureAwait(false);
            if (outcome == InterruptionOutcome.TimedOut)
            {
                ctx.Log.Warn($"step {node.Id} 中断等待超时：{reason}");
                ctx.ReportStep(node.Id, TaskRunStatus.Failed, $"interrupted:{reason}");
                return ActionResult.Fail($"interrupted:{reason}", needsRecovery: true);
            }

            // 回来后必须重新取帧：中断前的画面已经作废（代次推进的意义就在这里）。
            if (await InterruptionWait.TryWaitFreshFrameAsync(ctx, ct).ConfigureAwait(false)) break;

            // 闸门开了但画面还没跟上：重新关闸，等下一轮。累计上限由 WaitInterruptionAsync 的预算兜底。
            ctx.Log.Warn($"step {node.Id} 闸门已开但仍无新鲜帧，重新关闸继续等");
            gate.Close("stale-frame");
        }

        switch (node)
        {
            // 续跑：上次已成功的动作 / 等待不再发输入，只补一条台账（台账不完整，下次续跑会再少一段）。
            case WaitNode wait when ctx.Resume?.CanSkip(wait.Id) == true:
                ctx.Checkpoint(wait.Id, "skipped(completed)");
                return ActionResult.Success;

            case ActionNode action when ctx.Resume?.CanSkip(action.Id) == true:
                ctx.Checkpoint(action.Id, "skipped(completed)");
                return ActionResult.Success;

            case SequenceNode seq:
                foreach (var child in seq.Children)
                {
                    var r = await ExecuteAsync(child, ctx, options, ct).ConfigureAwait(false);
                    if (!r.Ok) return r with { Reason = $"{child.Id}: {r.Reason}" };
                }

                return ActionResult.Success;

            case ParallelNode par:
            {
                // 并行分支共享一条输入租约：必须围栏，否则两个分支的键会交错（评审 P2-2）。
                ctx.Input.FenceInput();
                ActionResult[] results;
                try
                {
                    results = await Task.WhenAll(par.Children.Select(c => ExecuteAsync(c, ctx, options, ct))).ConfigureAwait(false);
                }
                finally
                {
                    ctx.Input.UnfenceInput();
                }

                var failures = results.Where(r => !r.Ok).ToArray();
                if (failures.Length == 0) return ActionResult.Success;
                return par.FailFast ? failures[0] : ActionResult.Success;
            }

            case DecisionNode dec:
            {
                var branch = dec.Predicate(ctx) ? dec.Then : dec.Else;
                return branch is null ? ActionResult.Success : await ExecuteAsync(branch, ctx, options, ct).ConfigureAwait(false);
            }

            case WaitNode wait:
                await Task.Delay(wait.Duration, ct).ConfigureAwait(false);
                return ActionResult.Success;

            case ActionNode action:
            {
                if (ctx.Resume is { RedoIrreversible: true } redo && redo.SkippedIds.Contains(action.Id))
                    ctx.ReportStep(action.Id, TaskRunStatus.Running, $"resume:redo-irreversible:{action.Id}");

                var timeout = action.Timeout ?? options.DefaultStepTimeout;
                // 环境类拦截（失焦/几何变化/窗口消失）允许“等回来再试同一个动作”，但必须两道闸：
                // 总轮数上限（防热循环）+ 同原因连续轮数上限（防“环境看似好了但画面还不对”的空转——
                // 那会每轮写三条日志加一条步骤，几十秒就把诊断包的 300 条步骤环整段挤掉）。
                var interruptCycles = 0;
                var sameReasonCycles = 0;
                string? lastBlockReason = null;

                for (var attempt = 1; attempt <= Math.Max(1, action.MaxAttempts); attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    ctx.ReportStep(action.Id, TaskRunStatus.Running, $"attempt {attempt}");

                    try
                    {
                        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        cts.CancelAfter(timeout);
                        var result = await action.Body(ctx, cts.Token).ConfigureAwait(false);
                        if (result.Ok)
                        {
                            ctx.Checkpoint(action.Id, attempt > 1 ? $"retried {attempt}" : null);
                            return result;
                        }

                        ctx.Log.Warn($"step {action.Id} failed: {result.Reason}");
                        if (attempt == action.MaxAttempts)
                        {
                            ctx.ReportStep(action.Id, TaskRunStatus.Failed, result.Reason);
                            return result;
                        }
                    }
                    catch (InputBlockedException ex)
                    {
                        // 守门拦截分两类（1-2）：
                        // - 环境类（失焦 / 几何变化 / 窗口消失）→ 关闸、等回来、恢复后重试同一个动作，
                        //   这次重试不消耗动作的重试次数：环境问题不该算在动作头上；
                        // - parallel-input 是并行围栏，属程序 bug，保持原来的“直接失败”。
                        if (!options.HasIrreversibleSteps && ctx.Interruption is { } blockedGate && InterruptionWait.IsRecoverable(ex.Reason))
                        {
                            sameReasonCycles = ex.Reason == lastBlockReason ? sameReasonCycles + 1 : 1;
                            lastBlockReason = ex.Reason;
                            interruptCycles++;
                            if (sameReasonCycles > InterruptionWait.MaxSameReasonCycles || interruptCycles > InterruptionWait.MaxCycles)
                            {
                                ctx.Log.Warn($"step {action.Id} 环境拦截（{ex.Reason}）同原因 {sameReasonCycles} 轮/累计 {interruptCycles} 轮未恢复，按需要恢复收场");
                                ctx.ReportStep(action.Id, TaskRunStatus.Failed, $"interrupted:{ex.Reason}");
                                return ActionResult.Fail($"interrupted:{ex.Reason}", needsRecovery: true);
                            }

                            blockedGate.Close(ex.Reason);
                            ctx.Log.Warn($"step {action.Id} 输入被拦（{ex.Reason}），转入中断等待（同原因第 {sameReasonCycles} 轮）");
                            ctx.ReportStep(action.Id, TaskRunStatus.Running, $"interrupted:{ex.Reason}");
                            var blocked = await InterruptionWait.WaitAsync(ctx, blockedGate, options, ct).ConfigureAwait(false);
                            if (blocked == InterruptionOutcome.TimedOut)
                            {
                                ctx.ReportStep(action.Id, TaskRunStatus.Failed, $"interrupted:{ex.Reason}");
                                return ActionResult.Fail($"interrupted:{ex.Reason}", needsRecovery: true);
                            }

                            // 闸门开了但画面还没跟上：重新关闸，下一轮再等（绝不在旧画面上重试动作）。
                            if (!await InterruptionWait.TryWaitFreshFrameAsync(ctx, ct).ConfigureAwait(false))
                            {
                                blockedGate.Close("stale-frame");
                            }

                            attempt--; // 上面 for 的 ++ 会把这次抵消掉：同一动作原样重试
                            continue;
                        }

                        // 守门拦截（并行围栏）：重试无意义，直接把原因交回上层。
                        ctx.Log.Warn($"step {action.Id} input blocked: {ex.Reason}");
                        ctx.ReportStep(action.Id, TaskRunStatus.Failed, ex.Reason);
                        return ActionResult.Fail($"input-blocked:{ex.Reason}", needsRecovery: ex.Reason != "parallel-input");
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (OperationCanceledException)
                    {
                        ctx.Log.Warn($"step {action.Id} timeout after {timeout.TotalSeconds:F1}s");
                        if (attempt == action.MaxAttempts)
                        {
                            ctx.ReportStep(action.Id, TaskRunStatus.Failed, "timeout");
                            return ActionResult.Fail("timeout", needsRecovery: true);
                        }
                    }
                }

                return ActionResult.Fail("unknown");
            }

            default:
                return ActionResult.Fail($"unsupported node {node.Id}");
        }
    }
}

