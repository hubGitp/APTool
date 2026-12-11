namespace XingYuan.Core.Gacha;

/// <summary>合并结论的三种去向。</summary>
public enum GachaMergeKind
{
    /// <summary>可以入库（含「缺编号、需人工核对」的行）。</summary>
    New,

    /// <summary>同身份同字段：已经存在，跳过即可，不算错误。</summary>
    Duplicate,

    /// <summary>同身份但字段不一致：不入库、不覆盖，交人工核对。</summary>
    Conflict,
}

/// <summary>单条合并结论。</summary>
/// <param name="Record">本条记录（原样，不做改写：冲突时也要保留新来的证据）。</param>
/// <param name="Kind">去向。</param>
/// <param name="Reason">具名原因：<c>identity-ambiguous</c> / <c>duplicate-conflict</c>；无问题时为 <c>null</c>。</param>
public sealed record GachaMergeEntry(GachaRecord Record, GachaMergeKind Kind, string? Reason);

/// <summary>一次合并的整体结论。</summary>
/// <param name="Entries">逐条结论，顺序与传入的 <c>incoming</c> 一致。</param>
public sealed record GachaMergeResult(IReadOnlyList<GachaMergeEntry> Entries)
{
    /// <summary>可入库条数。</summary>
    public int NewCount => Entries.Count(static entry => entry.Kind == GachaMergeKind.New);

    /// <summary>重复条数。</summary>
    public int DuplicateCount => Entries.Count(static entry => entry.Kind == GachaMergeKind.Duplicate);

    /// <summary>冲突条数。</summary>
    public int ConflictCount => Entries.Count(static entry => entry.Kind == GachaMergeKind.Conflict);
}

/// <summary>
/// 抽卡记录按身份去重合并（计划 3-4 第二节第 3 条）。
///
/// <para>
/// 身份＝档案 + 服区 + 来源命名空间 + 来源记录编号。只有这四样齐全才敢自动判重；
/// 缺编号的行一律 <see cref="GachaMergeKind.New"/> + <c>identity-ambiguous</c>，
/// 绝不拿「卡池 + 物品 + 时间」兜底匹配——同一秒抽到两件同名物品完全合法，
/// 硬合并会把两条独立证据压成一条，统计从此偏小且无从发现。
/// </para>
///
/// <para>
/// 冲突（同身份、字段不一致）既不进 New 也不覆盖旧值：调用方据此把这一条挂到人工核对队列，
/// 两条原始证据都留着。
/// </para>
/// </summary>
public static class GachaDedupe
{
    /// <summary>缺编号：这条没有稳定身份，需要人工核对后才能入库。</summary>
    private const string AmbiguousReason = "identity-ambiguous";

    /// <summary>同身份但字段不一致。</summary>
    private const string ConflictReason = "duplicate-conflict";

    /// <summary>
    /// 唯一身份键：档案 + 服区 + 来源命名空间 + 来源编号。<see cref="GachaRecord.SourceId"/> 为
    /// <c>null</c> 时返回 <c>null</c>（没有身份可算）。分隔符与反斜杠做转义，避免
    /// <c>"a|b"</c> 与 <c>"a" + "b"</c> 拼出同一个键。
    /// </summary>
    public static string? IdentityKey(string accountId, GachaRecord record)
    {
        if (record is null || record.SourceId is not { } sourceId) return null;
        return string.Join(
            '|',
            Escape(accountId ?? string.Empty),
            Escape(record.RegionId ?? string.Empty),
            Escape(record.SourceNamespace ?? string.Empty),
            sourceId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// 把 <paramref name="incoming"/> 逐条与 <paramref name="existing"/>（以及本批已接受的行）比对。
    ///
    /// <para>
    /// 本批内部也判重：同一批文件里同编号出现两次，第二次照样是 Duplicate / Conflict，
    /// 否则一次导入就能把冲突写进库里。
    /// </para>
    ///
    /// <para>
    /// <paramref name="existing"/> 里缺编号的行不参与比对（没有身份，拿来判重只会误伤）；
    /// 集合里混进 <c>null</c> 只可能是调用方 bug，这里跳过而不是直接炸掉整次导入。
    /// </para>
    /// </summary>
    public static GachaMergeResult Merge(string accountId, IEnumerable<GachaRecord> existing, IEnumerable<GachaRecord> incoming)
    {
        var known = new Dictionary<string, GachaRecord>(StringComparer.Ordinal);
        if (existing is not null)
        {
            foreach (var record in existing)
            {
                if (IdentityKey(accountId, record) is not { } key) continue;
                // 旧数据同身份出现多条：留最早那条当比对基准，后面那条的真伪不在这里裁决。
                known.TryAdd(key, record);
            }
        }

        var entries = new List<GachaMergeEntry>();
        if (incoming is null) return new GachaMergeResult(entries);

        foreach (var record in incoming)
        {
            if (record is null) continue;

            if (IdentityKey(accountId, record) is not { } key)
            {
                entries.Add(new GachaMergeEntry(record, GachaMergeKind.New, AmbiguousReason));
                continue;
            }

            if (known.TryGetValue(key, out var existingRecord))
            {
                entries.Add(SameFields(existingRecord, record)
                    ? new GachaMergeEntry(record, GachaMergeKind.Duplicate, null)
                    : new GachaMergeEntry(record, GachaMergeKind.Conflict, ConflictReason));
                continue;
            }

            // 本批内后续同编号的行要能认出这一条，所以接受后立刻进比对表。
            known[key] = record;
            entries.Add(new GachaMergeEntry(record, GachaMergeKind.New, null));
        }

        return new GachaMergeResult(entries);
    }

    /// <summary>
    /// 判重比对的字段：卡池、物品、稀有度、UTC 时间（精度不参与：同一时刻的分钟级与秒级记录
    /// 是同一个事实的两种抄写，不该判冲突）。<see cref="GachaRecord.OccurredAt"/> 按 UTC 比较，
    /// 这样即便有人手工造了带偏移的记录也不会误判。
    /// </summary>
    private static bool SameFields(GachaRecord left, GachaRecord right)
        => string.Equals(left.PoolId, right.PoolId, StringComparison.Ordinal)
            && string.Equals(left.ItemName, right.ItemName, StringComparison.Ordinal)
            && left.Rarity == right.Rarity
            && left.OccurredAt.UtcDateTime == right.OccurredAt.UtcDateTime;

    private static string Escape(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("|", "\\|", StringComparison.Ordinal);
}
