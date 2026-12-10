using System.Text.Json.Nodes;
using XingYuan.Core;
using XingYuan.Core.Capture;
using XingYuan.Core.Frames;
using XingYuan.Core.Logging;
using XingYuan.Core.Tasks;
using XingYuan.Worker.Native;

namespace XingYuan.Worker;

/// <summary>
/// 中断判定：把“环境还能不能用”变成对 <see cref="InterruptionGate"/> 的一次关/开动作。
///
/// 从 <see cref="ObserveHost"/> 拆出来（评审 1-2 第 S7 条：那个文件 342 行，超了方案自己写的
/// “新建文件各自 ≤300 行”红线）。它只管判定，不管线程与场景，职责单一。
///
/// 判定口径（这是 1-2 的核心，写清楚免得后人再猜）：
/// - <b>只有“没有新帧”不算中断</b>：WGC 只在画面变化时出帧，静止画面本来就是 0 新帧；
/// - <c>IsIconic</c>（最小化）/ <c>!IsWindow</c>（窗口没了）是明确的故障，<b>立刻关闸</b>——
///   静止画面永远不会让窗口最小化，所以这里不需要再等 2 秒确认；
/// - 采集侧自报故障（<see cref="CaptureFailure"/>）且已 2 秒没有新帧，才判 <c>capture:xxx</c>；
/// - 恢复 = 窗口在前台 <b>且</b>“关闸之后确实产生过证据”（真帧或静止画面的确认点），连续 2 拍（约 200ms）才开闸，避免前台抖动。
/// </summary>
internal sealed class InterruptDetector
{
    /// <summary>采集侧自报故障后，多久没有新帧才算中断（≈60 帧间隔，远大于 400ms 的帧龄上限）。</summary>
    private const double InterruptionFrameAgeMs = 2000;

    private readonly InterruptionGate _gate;
    private readonly WorkerState _state;

    private nint _handle;
    private int _healthyTicks;

    public InterruptDetector(InterruptionGate gate, WorkerState state)
    {
        _gate = gate;
        _state = state;
    }

    public nint Handle => _handle;

    /// <summary>绑定目标窗口（采集起来时调）。</summary>
    public void Bind(nint handle)
    {
        _handle = handle;
        _healthyTicks = 0;
    }

    /// <summary>解绑（采集停下时调）。解绑后本检测器不再做任何判定，也不会误关闸。</summary>
    public void Unbind()
    {
        _handle = 0;
        _healthyTicks = 0;
    }

    /// <summary>
    /// 跑一拍判定。返回 true 表示**这一拍刚刚开了闸**（调用方据此清掉“中断前的场景结论”）。
    /// </summary>
    public bool Evaluate(IFrameSource source)
    {
        var handle = _handle;
        if (handle == 0) return false;

        // 回放换的是假帧源，与真实窗口无关；暂停是用户要求，采集停出帧是预期行为——都不判中断。
        if (_state.Is(WorkerState.Replaying)) return false;
        if (_state.Is(WorkerState.Paused)) return false;

        if (!Win32.IsWindow(handle)) return Closes("window-gone");
        if (Win32.IsIconic(handle)) return Closes("minimized");

        var stats = source.Snapshot();
        if (stats.LastFrameAgeMs > InterruptionFrameAgeMs && stats.LastFailure != CaptureFailure.None)
        {
            return Closes($"capture:{stats.LastFailure}");
        }

        if (!_gate.IsClosed)
        {
            _healthyTicks = 0;
            return false;
        }

        // 恢复判据（评审 1-2 第 M2 条 → 1-13 收紧为“认证据”）：判“关闸之后有没有产生过证据”，而不是“这一帧新不新”。
        // 两个 age 都出自同一个 Clock：关闸之后产生的证据，age 必然小于“已经关闸多久”；
        // 这一比较对静止画面同样成立（之后不再来帧、age 同步增长，不等式不会翻转），
        // 也不需要在关闸那一刻记“帧水位”——那会漏掉关闸后一拍内到达的帧，导致永远开不了闸。
        // 1-13 起“证据”包含确认点：静止页上画面不动也不会停止确认，所以玩家不用先动一下鼠标才能恢复。
        // 确认点只在采集健康时打（FrameConfirm.ShouldConfirm 的四条前置条件），采集卡死时帧龄与确认龄
        // 都只涨不刷，闸门照旧不开——1-2 挡住的老风险仍然堵着。
        var producedAfterClose = stats.TotalFrames > 0
            && FrameConfirm.ProducedSinceClose(stats.LastFrameAgeMs, source.FrameConfirmAgeMs, _gate.ClosedForMs);
        var foreground = GameWindowFinder.IsForeground(handle);
        if (!foreground || !producedAfterClose)
        {
            _healthyTicks = 0;
            return false;
        }

        // 连着两拍（≈200ms）都健康才开闸：前台抖动 + DWM 节流会让单拍结论不稳。
        if (++_healthyTicks < 2) return false;
        _healthyTicks = 0;
        _gate.Open();
        return true;
    }

    /// <summary>QueryState / 诊断包里的中断字段。</summary>
    public bool IsBlocked => _gate.IsClosed;

    public JsonObject DescribeFields() => new()
    {
        ["interrupted"] = _gate.IsClosed,
        ["interruptReason"] = _gate.Reason,
        ["interruptForMs"] = Math.Round(_gate.ClosedForMs, 0),
        ["interruptGeneration"] = _gate.Generation,
    };

    private bool Closes(string reason)
    {
        _healthyTicks = 0;
        _gate.Close(reason);
        return false;
    }
}
