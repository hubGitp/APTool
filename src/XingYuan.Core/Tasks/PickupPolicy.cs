using XingYuan.Core.Vision;

namespace XingYuan.Core.Tasks;

/// <summary>拒绝理由的字面量。日志、台账、断言都用这几串，改名等于改协议。</summary>
public static class PickupReasons
{
    public const string Pick = "pick";
    public const string NoCandidates = "no-candidates";
    public const string Blacklisted = "blacklisted";
    public const string NotWhitelisted = "not-whitelisted";
    public const string RowDone = "row-done";
    public const string LowScore = "low-score";
    public const string OutOfBand = "out-of-band";
    public const string RowGone = "row-gone";
    public const string LootGrew = "loot-grew";
    public const string ConfirmFailed = "confirm-failed";
    /// <summary>点了却一直等不到“点击之后采到的帧”（采集掉线/画面冻结）：按未确认收工，别把这一行永远挂着。</summary>
    public const string ConfirmTimeout = "confirm-timeout";
    /// <summary>点了还没等到新帧：不算一次确认，只是等游戏把这一下画出来。</summary>
    public const string WaitingFrame = "waiting-frame";
}

public readonly record struct PickupDecision(bool Click, InteractionCandidate? Target, string Reason)
{
    public static PickupDecision Reject(string reason) => new(false, null, reason);
}

/// <summary>
/// 点不点的唯一裁决处（纯函数，不看帧、不碰输入）。
///
/// 优先级不是随便排的：黑名单先于白名单（黑名单里的模板确实在模板表里，先判白名单就漏了），
/// 分数最后判（“这行有东西但不像已知图标”和“这行是已知图标但不能点”是两回事，日志要看得出区别）。
/// </summary>
public sealed class PickupPolicy
{
    private readonly InteractTemplateSet _templates;

    public PickupPolicy(InteractTemplateSet templates, double? minScore = null)
    {
        _templates = templates;
        MinScore = Math.Clamp(minScore ?? templates.Threshold, InteractTemplateSet.MinThreshold, InteractTemplateSet.MaxThreshold);
    }

    public double MinScore { get; }

    /// <summary>
    /// “这一行空了”的分界：低于它扫出来的东西连半个图标都不像（实测异类上界 0.151、半遮挡 0.396）。
    /// 它把“空了/列表收缩”与“被压住了看不清”分开——后者不能算确认，也不能挪行号。
    /// </summary>
    public const double EmptyScore = 0.25;

    /// <summary>
    /// 全部候选过一遍，分数从高到低取第一个“能点”的。全不能点时返回最高分那条的拒因——
    /// 只有一个理由可报，报最能解释“屏幕上那行是什么”的那条。
    /// </summary>
    public PickupDecision Decide(IReadOnlyList<InteractionCandidate> candidates, IReadOnlySet<int> doneRows, InteractionBand band)
    {
        if (candidates.Count == 0) return PickupDecision.Reject(PickupReasons.NoCandidates);

        PickupDecision? firstReject = null;
        var ordered = candidates.Count == 1 ? candidates : candidates.OrderByDescending(x => x.Score).ToArray();
        foreach (var candidate in ordered)
        {
            var reason = Reject(candidate, doneRows, band);
            if (reason is null) return new PickupDecision(true, candidate, PickupReasons.Pick);
            firstReject ??= PickupDecision.Reject(reason);
        }

        return firstReject ?? PickupDecision.Reject(PickupReasons.NoCandidates);
    }

    private string? Reject(in InteractionCandidate candidate, IReadOnlySet<int> doneRows, InteractionBand band)
    {
        if (_templates.IsBlacklisted(candidate.TemplateId)) return PickupReasons.Blacklisted;
        if (!_templates.IsKnown(candidate.TemplateId)) return PickupReasons.NotWhitelisted;
        if (!band.TryRowRect(candidate.RowIndex, out _)) return PickupReasons.OutOfBand;
        if (doneRows.Contains(candidate.RowIndex)) return PickupReasons.RowDone;
        if (candidate.Score < MinScore) return PickupReasons.LowScore;
        return null;
    }
}
