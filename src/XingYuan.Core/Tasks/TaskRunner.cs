using XingYuan.Core.Capture;
using XingYuan.Core.Diagnostics;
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
    public static readonly PositionSnapshot Unknown = new(0, 0, 0, "unknown", 0, 0);

    public bool IsFresh(long nowTicks, double maxAgeMs = 300)
        => TimestampTicks != 0 && Clock.TicksToMs(nowTicks - TimestampTicks) <= maxAgeMs;

    public bool IsReliable => Confidence >= 0.6 && Scene != "unknown";
}

/// <summary>
/// 任务上下文：一次运行里所有能力都从这里拿，禁止任务自己去 new 采集/输入。
/// </summary>
public sealed class TaskContext
{
    public TaskContext(
        string runId,
        IFrameSource frames,
        InputArbiter input,
        IRunStore store,
        AgentLog log,
        Func<PositionSnapshot> positionProvider,
        PauseToken? pause = null)
    {
        RunId = runId;
        Frames = frames;
        Input = input;
        Store = store;
        Log = log;
        PositionProvider = positionProvider;
        Pause = pause ?? new PauseToken();
    }

    public string RunId { get; }
    public IFrameSource Frames { get; }
    public InputArbiter Input { get; }
    public IRunStore Store { get; }
    public AgentLog Log { get; }
    public Func<PositionSnapshot> PositionProvider { get; }

    /// <summary>任务级暂停闸门：Pause 后节点不再开新的一步，Resume 从当前节点继续。</summary>
    public PauseToken Pause { get; }

    public PositionSnapshot Position => PositionProvider();

    /// <summary>本次运行持有的输入租约；由 TaskRunner 挂载，任务只准通过它发输入。</summary>
    public InputLease? InputLease { get; private set; }

    internal void AttachLease(InputLease? lease) => InputLease = lease;

    /// <summary>取一帧并把 ROI 换算好；拿不到帧时返回 null（任务必须把它当“暂停”而不是失败）。</summary>
    public FrameContext? TryFrame(long staleMs = 400)
    {
        if (!Frames.TryGetLatest(out var lease)) return null;
        var age = Clock.AgeMs(lease.Meta.TimestampTicks);
        if (age > staleMs)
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

        var screen = Coordinates.FrameToScreen(frame.Lease.Meta.ClientRect, px, py);
        InputLease.Click((int)Math.Round(screen.X), (int)Math.Round(screen.Y), button);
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

            // 不实现的策略要显式拒绝，不能让调用方以为开启了断点续跑（评审 P2-1）。
            if (options.Resume == ResumePolicy.FromLastCheckpoint)
            {
                ctx.Store.RunFinished(ctx.RunId, TaskRunStatus.Failed, "resume-not-implemented");
                _log.Error($"task {graph.Id} 请求 FromLastCheckpoint，但运行器尚未实现检查点重入，已拒绝");
                return new TaskOutcome(ctx.RunId, graph.Id, TaskRunStatus.Failed, "resume-not-implemented", TimeSpan.Zero);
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
                    // 接着第一步的 400ms 帧龄校验又把它拒掉——任务 0.0s 失败（二次连接实测踩到）。
                    var fresh = firstLease.Meta.IsFresh(Clock.NowTicks());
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
            var freshDeadline = Clock.NowTicks() + Clock.MsToTicks(1500);
            while (Clock.NowTicks() < freshDeadline)
            {
                if (ctx.Frames.TryGetLatest(out var probe))
                {
                    var fresh = probe.Meta.IsFresh(Clock.NowTicks());
                    probe.Dispose();
                    if (fresh) break;
                }

                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }

        switch (node)
        {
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
                var timeout = action.Timeout ?? options.DefaultStepTimeout;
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
                        // 守门拦截（失焦/几何变化/并行围栏）：重试无意义，直接把原因交回上层。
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

