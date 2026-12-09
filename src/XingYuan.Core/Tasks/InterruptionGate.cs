using XingYuan.Core.Diagnostics;
using XingYuan.Core.Logging;

namespace XingYuan.Core.Tasks;

/// <summary>中断等待的结局。</summary>
public enum InterruptionOutcome
{
    /// <summary>闸门本来就是开的，动作可以照常执行。</summary>
    Open = 0,
    /// <summary>等到了开闸（环境回来了）。</summary>
    Resumed = 1,
    /// <summary>等到上限还没开闸：任务按“需要恢复”结束，理由写明原因。</summary>
    TimedOut = 2,
}

/// <summary>
/// 中断闸门：把“环境暂时不能用”与“动作本身失败”分开。
///
/// 判据是两条，缺一不可：
/// - 只有“没有新帧”不算中断（WGC 只在画面变化时出帧，静止画面本来就是 0 新帧）；
/// - 只有明确的窗口/采集故障、或者守门明确拒发（失焦、几何变化、窗口消失）才算。
///
/// 语义借 AzurAssistant 的 <c>TaskPauseController</c>（机制借鉴，实现重写）：关闸不加代次，
/// 开闸代次 +1 —— 代次变化就是“之前所有观察结论作废”的唯一标志，恢复后必须先重新看一帧。
/// 与 <see cref="PauseToken"/> 的区别：暂停是用户要求、不会超时；中断是环境故障、必须设上限，
/// 否则“等回来”会变成永久卡死。
/// </summary>
public sealed class InterruptionGate
{
    private readonly object _gate = new();
    private readonly AgentLog? _log;

    private bool _closed;
    private string _reason = string.Empty;
    private int _generation;
    private long _closedAtTicks;
    private TaskCompletionSource<bool> _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public InterruptionGate(AgentLog? log = null) => _log = log;

    public bool IsClosed
    {
        get { lock (_gate) return _closed; }
    }

    /// <summary>当前中断原因（<c>minimized</c> / <c>window-gone</c> / <c>capture:xxx</c> / 守门给的 <c>not-foreground</c> 等）。</summary>
    public string Reason
    {
        get { lock (_gate) return _reason; }
    }

    /// <summary>开闸次数。每次开闸 +1，任务据此判断“我的观察能不能复用”。</summary>
    public int Generation
    {
        get { lock (_gate) return _generation; }
    }

    /// <summary>关闸多久了（毫秒）。没关闸时是 0。</summary>
    public double ClosedForMs
    {
        get { lock (_gate) return _closed ? Clock.AgeMs(_closedAtTicks) : 0; }
    }

    /// <summary>
    /// 关闸。重复关闸只允许**更具体**的原因覆盖较粗的原因，不推进代次（代次只由“真的开过一次”推进）。
    /// 为什么要定优先级：任务侧守门分流用的是粗原因（<c>not-foreground</c>），它可能晚于观察线程
    /// 写下的 <c>minimized</c>/<c>window-gone</c> 到达；若“最新为准”，用户看到的失败理由会从
    /// “窗口被最小化”退化成“不在前台”，排障时反而更糊涂。
    /// </summary>
    public void Close(string reason)
    {
        lock (_gate)
        {
            if (_closed)
            {
                if (Priority(reason) > Priority(_reason))
                {
                    _reason = reason;
                }

                return;
            }

            _closed = true;
            _reason = reason;
            _closedAtTicks = Clock.NowTicks();
            _opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        _log?.Info($"中断：{reason}（任务将在节点边界等住，不发输入）");
    }

    /// <summary>关闸原因的“具体程度”：数字越大越具体，只允许升序覆盖。</summary>
    private static int Priority(string? reason) => reason switch
    {
        "window-gone" => 5,
        "minimized" => 4,
        var s when s is not null && s.StartsWith("capture:", StringComparison.Ordinal) => 3,
        "not-foreground" => 2,
        "geometry-changed" => 1,
        _ => 0,
    };

    /// <summary>开闸。没关着时是空操作，但同样推进代次（“观察结论作废”永远是安全的）。</summary>
    public void Open()
    {
        TaskCompletionSource<bool>? opened;
        string was;
        lock (_gate)
        {
            _generation++;
            if (!_closed)
            {
                return;
            }

            was = _reason;
            _closed = false;
            _reason = string.Empty;
            opened = _opened;
        }

        _log?.Info($"中断恢复：{was}（代次 → {Generation}，动作前必须重新取帧）");
        opened?.TrySetResult(true);
    }

    /// <summary>
    /// 等开闸。<paramref name="maxWait"/> 是这次等待的上限（任务级可配）。
    /// 未关闸立即返回 <see cref="InterruptionOutcome.Open"/>；超时返回 <see cref="InterruptionOutcome.TimedOut"/>。
    /// </summary>
    public async Task<InterruptionOutcome> WaitAsync(TimeSpan maxWait, CancellationToken ct)
    {
        TaskCompletionSource<bool> waiting;
        string reason;
        lock (_gate)
        {
            if (!_closed) return InterruptionOutcome.Open;
            waiting = _opened;
            reason = _reason;
        }

        _log?.Info($"任务等待中断恢复：{reason}（上限 {maxWait.TotalSeconds:F0}s）");

        // 与 LongCommandDispatcher 同一写法：可取消的定时器 + 边界复核，
        // 既不留悬挂定时器，也不会把“刚好在边界上开闸”误判成超时。
        // 令牌必须链上任务取消：否则 Stop / F10 会卡在这里等满上限（默认 2 分钟）才收摊。
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var expired = await Task.WhenAny(waiting.Task, Task.Delay(maxWait, linked.Token)).ConfigureAwait(false) != waiting.Task;
        linked.Cancel();

        if (waiting.Task.IsCompleted) return InterruptionOutcome.Resumed;
        if (!expired) return InterruptionOutcome.Resumed;

        ct.ThrowIfCancellationRequested();
        _log?.Warn($"中断等待超时：{reason} 已持续 {maxWait.TotalSeconds:F0}s");
        return InterruptionOutcome.TimedOut;
    }
}
