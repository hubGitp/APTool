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

    /// <summary>Idle/Rejected 每轮都一样，要退避一下再看，否则等于空转刷帧。</summary>
    public bool ShouldBackoff => Kind is PickupKind.Idle or PickupKind.Rejected;

    public bool IsConfirmation => Kind is PickupKind.Confirmed or PickupKind.Unconfirmed;
}

public sealed record PickupLimits(int MaxClicks = 20, int MaxRounds = 600);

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
    private readonly InteractTemplateSet _templates;
    private readonly HashSet<int> _done = new();
    private InteractionCandidate? _pending;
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

    public bool Finished { get; private set; }

    /// <summary>一行可解析的收尾结论：日志与台账都用它，避免两处各拼一套字段。</summary>
    public string Summary => $"clicks={Clicks} confirmed={Confirmed} unconfirmed={Unconfirmed} rows={_done.Count} rounds={Rounds}";

    /// <summary>
    /// 推一轮。构造函数之外的唯一入口，调用方循环到 <see cref="Finished"/> 为 true。
    /// <paramref name="click"/> 收到的是帧内像素坐标，抛异常即视为点击失败（本轮不记点击）。
    /// </summary>
    public PickupTick Tick(FrameBuffer frame, Action<Vec2> click)
    {
        if (Finished) return new PickupTick(PickupKind.Finished, "finished");
        Rounds++;
        var candidates = _templates.Scan(frame, Band);

        if (_pending is { } pending)
        {
            var rowBest = RowBest(candidates, pending.RowIndex);
            // 两种生效证据：这一行不再是原来那个图标（消失/换内容），或掉落图标比点击前更多。
            var gone = rowBest is null || rowBest.Value.Score < Policy.MinScore;
            var lootGrew = CountLoot(candidates) > _lootBefore;
            _pending = null;
            if (gone || lootGrew)
            {
                Confirmed++;
                return new PickupTick(PickupKind.Confirmed, gone ? PickupReasons.RowGone : PickupReasons.LootGrew, pending);
            }

            Unconfirmed++;
            return new PickupTick(PickupKind.Unconfirmed, PickupReasons.ConfirmFailed, pending);
        }

        if (Clicks >= Limits.MaxClicks) return Finish($"max-clicks:{Limits.MaxClicks}");
        if (Rounds >= Limits.MaxRounds) return Finish($"max-rounds:{Limits.MaxRounds}");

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
        return new PickupTick(PickupKind.Clicked, PickupReasons.Pick, target);
    }

    private PickupTick Finish(string reason)
    {
        Finished = true;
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
}
