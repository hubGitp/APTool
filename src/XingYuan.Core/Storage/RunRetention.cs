namespace XingYuan.Core.Storage;

/// <summary>
/// 台账保留策略（1-11）：超过窗口的运行与事件在启动时删掉，让 <c>runs.db</c> 有上界。
///
/// 默认值刻意离本机现状（1635 个运行、642 条事件）很远——升级当天一行都不会被删，
/// 治理从「历史真的堆起来之后」才开始生效。这是删数据，宁可晚删也不能早删。
///
/// 两档窗口是「都要满足才删」：只要一段历史还落在运行数窗口或时间窗口中的任意一个里，就不动它。
/// 未收尾的运行（<c>has_end=0</c>，也就是「中断且可续」的那批）不在候选范围里，任何策略都删不到。
/// </summary>
/// <param name="KeepRuns">保留最近多少个已收尾运行（按 <c>started_at</c> 倒序）。</param>
/// <param name="KeepDays">保留最近多少天内的已收尾运行；与 <paramref name="KeepRuns"/> 取保守侧。</param>
/// <param name="BudgetMs">本次启动允许花在维护上的毫秒数：超了就停下，下次启动接着删。</param>
/// <param name="MaxEvents">事件表行数上限（兜单个长跑把 <c>events</c> 撑爆）；<c>0</c> 表示不做这一档。</param>
/// <param name="EventKeepMin">无论如何至少保留多少条最新事件：刚回来就要看时间线的那几条不能被删。</param>
public sealed record RunRetention(
    int KeepRuns = 2_000,
    int KeepDays = 90,
    int BudgetMs = 250,
    int MaxEvents = 200_000,
    int EventKeepMin = 2_000)
{
    public static RunRetention Default { get; } = new();
}

/// <summary>
/// 一次维护的结果。不给调用方 throws——维护失败只能是「这次没删成」，绝不能连带台账不可用。
/// </summary>
/// <param name="RunsDeleted">删掉的运行行数。</param>
/// <param name="StepsDeleted">随之删掉的步骤行数。</param>
/// <param name="EventsDeleted">删掉的事件行数（运行级联 + 行数上限两档合计）。</param>
/// <param name="ElapsedMs">本轮维护耗时。</param>
/// <param name="Skipped">预算为 0 时整轮跳过。</param>
/// <param name="Partial">预算用完提前收工，剩下的下次启动继续。</param>
/// <param name="Note">异常/兜底原因，正常为 <c>null</c>（降级必须留痕）。</param>
public sealed record StoreMaintenance(
    int RunsDeleted,
    int StepsDeleted,
    int EventsDeleted,
    long ElapsedMs,
    bool Skipped,
    bool Partial,
    string? Note)
{
    public static StoreMaintenance Nothing { get; } = new(0, 0, 0, 0, false, false, null);

    /// <summary>本轮真的删了东西吗。</summary>
    public bool Any => RunsDeleted > 0 || StepsDeleted > 0 || EventsDeleted > 0;

    /// <summary>一行简报；<c>pages</c>/<c>free</c> 由调用方补在尾部（那要连接，本类型不持有）。</summary>
    public string Describe()
    {
        var head = $"run store: maintain deleted-runs={RunsDeleted} deleted-steps={StepsDeleted} " +
            $"deleted-events={EventsDeleted} in {ElapsedMs}ms";
        if (Skipped) head += "（本轮跳过：预算为 0）";
        if (Partial) head += "（预算用完，下次启动继续）";
        return Note is null ? head : $"{head}（{Note}）";
    }
}
