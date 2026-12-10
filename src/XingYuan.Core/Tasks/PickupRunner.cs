using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Vision;

namespace XingYuan.Core.Tasks;

public enum PickupKind
{
    /// <summary>屏幕上没有候选行（列表空/不在场景里）。</summary>
    Idle,

    /// <summary>有候选行，但全被策略拒了。拒因在 <see cref="PickupTick.Reason"/>。</summary>
    Rejected,

    /// <summary>这一轮点下去了，等下一帧确认。</summary>
    Clicked,

    /// <summary>上一轮的点击被证实生效（行消失 / 掉落图标变多）。</summary>
    Confirmed,

    /// <summary>上一轮的点击没看到变化。按“不重复点同一行”处理，计入 unconfirmed。</summary>
    Unconfirmed,

    /// <summary>到上限，收工。</summary>
    Finished,
}

public readonly record struct PickupTick(PickupKind Kind, string Reason, InteractionCandidate? Target = null)
{
    /// <summary>只有 Clicked 才该真的点鼠标——其余一律不动输入。</summary>
    public bool ShouldClick => Kind == PickupKind.Clicked;

    /// <summary>Idle/Rejected 每轮都一样，要退避一下再看；Clicked 之后也要退——等游戏把这一下点击画出来。</summary>
    public bool ShouldBackoff => Kind is PickupKind.Idle or PickupKind.Rejected or PickupKind.Clicked;

    public bool IsConfirmation => Kind is PickupKind.Confirmed or PickupKind.Unconfirmed;
}

/// <param name="ConfirmTimeoutMs">点了之后多久还没等到“点击之后采到的帧”就按未确认收工（1500ms ≈ 30 帧，远大于 DWM 延迟）。</param>
public sealed record PickupLimits(
    int MaxClicks = 20,
    int MaxRounds = 600,
    double ConfirmSettleMs = 50,
    double ConfirmTimeoutMs = 1500);

/// <summary>
/// 拾取环的状态机：喂一帧，返回这一轮该做什么；真正点击由调用方传入的委托完成
/// （Worker 里是 <c>TaskContext.ClickFramePixel</c>，测试里是记录坐标的 lambda）。
///
/// <para>
/// 放在 Core 而不是 Worker 的理由：这条环是“看得对、点得准、点了不重复”的全部逻辑，
/// 只有能拿合成帧驱动它，200 次“零漏按零误点”才是可复现的断言，而不是靠真机碰运气。
/// </para>
///
/// <para>一次只点一行：点完必须下一帧确认，不确认不再点——这就是“零误点”的结构性保证。</para>
/// </summary>
public sealed class PickupRunner
{
    /// <summary>点击完成后还要再等的余量（毫秒），见 <see cref="Tick"/> 的确认闸。</summary>
    private readonly InteractTemplateSet _templates;
    private readonly HashSet<int> _done = new();
    private InteractionCandidate? _pending;
    private long _pendingAfterTicks;
    private int _lootBefore;

    public PickupRunner(InteractTemplateSet templates, InteractionBand? band = null, PickupPolicy? policy = null, PickupLimits? limits = null)
    {
        if (templates.Count == 0) throw new ArgumentException("模板集为空，拾取环没有意义", nameof(templates));
        _templates = templates;
        Band = band ?? templates.Band ?? InteractionBand.Default;
        if (!Band.IsValid) throw new ArgumentException($"条带非法：{Band}", nameof(band));
        Policy = policy ?? new PickupPolicy(templates);
        Limits = limits ?? new PickupLimits();
    }

    public InteractionBand Band { get; }

    public PickupPolicy Policy { get; }

    public PickupLimits Limits { get; }

    public int Rounds { get; private set; }

    public int Clicks { get; private set; }

    public int Confirmed { get; private set; }

    public int Unconfirmed { get; private set; }

    public int IdleRounds { get; private set; }

    public int RejectedRounds { get; private set; }

    public IReadOnlyCollection<int> DoneRows => _done;

    /// <summary>清空行号记忆（中断代次变化后调用：中断前的“哪几行点过”对新画面不作数）。</summary>
    public void ResetRows() => _done.Clear();

    public bool Finished { get; private set; }


    /// <summary>收工原因（<c>max-clicks</c> / <c>max-rounds</c>）：只进日志与台账，不改 Summary 口径。</summary>
    public string? FinishReason { get; private set; }
    /// <summary>一行可解析的收尾结论：日志与台账都用它，避免两处各拼一套字段。</summary>
    public string Summary => $"clicks={Clicks} confirmed={Confirmed} unconfirmed={Unconfirmed} rows={_done.Count} rounds={Rounds}";

    /// <summary>
    /// 推一轮。构造函数之外的唯一入口，调用方循环到 <see cref="Finished"/> 为 true。
    /// <paramref name="click"/> 收到的是帧内像素坐标，抛异常即视为点击失败（本轮不记点击）。
    /// </summary>
    public PickupTick Tick(FrameBuffer frame, Action<Vec2> click, long nowTicks = 0)
    {
        if (Finished) return new PickupTick(PickupKind.Finished, "finished");
        if (nowTicks == 0) nowTicks = Clock.NowTicks();
        Rounds++;
        var candidates = _templates.Scan(frame, Band);

        if (_pending is { } pending)
        {
            // 确认必须看“点击完成之后”采到的帧：点击本身要 40ms（InputArbiter 15+25），
            // 这段时间里发布的帧还是点击前的画面，用它判就成了每次点完都记 unconfirmed，
            // 而 unconfirmed 的行留在 _done 里再也不点——那件东西整局漏掉（深审 M3）。
            // 余量 50ms：DWM 帧有一到两帧延迟，只判“晚于点击完成”仍可能拿到点击前的画面。
            if (frame.Meta.TimestampTicks < _pendingAfterTicks + Clock.MsToTicks(Limits.ConfirmSettleMs))
            {
                // 采集掉线或画面冻结时这条分支会永远等下去：既不算确认也不算未确认，收尾统计少一件，
                // 行号记忆也停在旧位置。超过窗口就按“未确认”收工（与点完看到没变化同一档处理，不重试点击）。
                if (Clock.TicksToMs(nowTicks - _pendingAfterTicks) >= Limits.ConfirmTimeoutMs)
                {
                    _pending = null;
                    Unconfirmed++;
                    return new PickupTick(PickupKind.Unconfirmed, PickupReasons.ConfirmTimeout, pending);
                }

                return new PickupTick(PickupKind.Idle, PickupReasons.WaitingFrame);
            }

            var rowBest = RowBest(candidates, pending.RowIndex);
            var score = rowBest?.Score ?? 0;
            // 三档分开，别把“看不清”当“没了”（深审 M2）：
            //   ① 空行/列表收缩：扫不出像样的图标 → 算确认；实测异类上界 0.151，取 0.25 做分界；
            //   ② 被压住：0.25 ~ 阈值（实测半遮挡 0.396）→ 那一行还在，既不确认也不挪行号；
            //   ③ 换图标：过了阈值但 TemplateId 变了 → 下面那行上移顶了进来。
            // 旧写法把 ①②③ 压成一句 `Score < 阈值`，遮挡一次就把 _done 的行号整体挪错。
            var emptied = score < PickupPolicy.EmptyScore;
            var shifted = rowBest is { } moved && moved.TemplateId != pending.TemplateId && score >= Policy.MinScore;
            // 生效证据二：掉落图标比点击前更多（拾取进背包的那一下）。
            var lootGrew = CountLoot(candidates) > _lootBefore;
            _pending = null;
            if (emptied || shifted)
            {
                ShiftDone(pending.RowIndex);
                Confirmed++;
                return new PickupTick(PickupKind.Confirmed, PickupReasons.RowGone, pending);
            }

            if (lootGrew)
            {
                Confirmed++;
                return new PickupTick(PickupKind.Confirmed, PickupReasons.LootGrew, pending);
            }

            Unconfirmed++;
            return new PickupTick(PickupKind.Unconfirmed, PickupReasons.ConfirmFailed, pending);
        }

        if (Clicks >= Limits.MaxClicks) return Finish($"max-clicks:{Limits.MaxClicks}");
        // 收工那一轮不干活：MaxRounds=N 就给足 N 轮扫描（旧写法把最后一轮吃掉，N=1 时一次没扫就收工）。
        if (Rounds > Limits.MaxRounds) return Finish($"max-rounds:{Limits.MaxRounds}");

        var decision = Policy.Decide(candidates, _done, Band);
        if (!decision.Click)
        {
            if (decision.Reason == PickupReasons.NoCandidates) IdleRounds++;
            else RejectedRounds++;
            return new PickupTick(decision.Reason == PickupReasons.NoCandidates ? PickupKind.Idle : PickupKind.Rejected, decision.Reason);
        }

        var target = decision.Target!.Value;
        click(target.FrameCenter(frame.Meta));
        Clicks++;
        _done.Add(target.RowIndex);
        _lootBefore = CountLoot(candidates);
        _pending = target;
        // 记“点击完成时刻”而不是“做决策那一帧”：点下去之后的帧才可能画出结果。
        _pendingAfterTicks = Clock.NowTicks();
        return new PickupTick(PickupKind.Clicked, PickupReasons.Pick, target);
    }

    private PickupTick Finish(string reason)
    {
        Finished = true;
        FinishReason = reason;
        return new PickupTick(PickupKind.Finished, reason);
    }

    private static InteractionCandidate? RowBest(IReadOnlyList<InteractionCandidate> candidates, int rowIndex)
    {
        InteractionCandidate? best = null;
        foreach (var candidate in candidates)
        {
            if (candidate.RowIndex != rowIndex) continue;
            if (best is null || candidate.Score > best.Value.Score) best = candidate;
        }

        return best;
    }

    private int CountLoot(IReadOnlyList<InteractionCandidate> candidates)
    {
        var count = 0;
        foreach (var candidate in candidates)
        {
            if (InteractTemplateSet.IsLootId(candidate.TemplateId) && candidate.Score >= Policy.MinScore) count++;
        }

        return count;
    }

    /// <summary>
    /// 取走一行后，它下面的行整体上移一格：行号记忆必须跟着移。
    /// 不移的话“已处理”会套在顶上来的下一个图标身上，每取一件就漏点一件（列表滚动场景）。
    /// </summary>
    private void ShiftDone(int removedRow)
    {
        if (_done.Count == 0) return;
        var shifted = new List<int>(_done.Count);
        foreach (var row in _done)
        {
            if (row == removedRow) continue;
            shifted.Add(row > removedRow ? row - 1 : row);
        }

        _done.Clear();
        foreach (var row in shifted) _done.Add(row);
    }
}
