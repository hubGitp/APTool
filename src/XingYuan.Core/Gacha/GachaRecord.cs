namespace XingYuan.Core.Gacha;

/// <summary>
/// 稀有度。只认 3 / 4 / 5 三档；解析不出来的记 <see cref="Unknown"/>，
/// 同时该条带上具名原因 <c>parse-bad-rarity</c>（见 <see cref="GachaParser"/>）。
/// </summary>
public enum GachaRarity
{
    Unknown = 0,
    R = 3,
    SR = 4,
    SSR = 5,
}

/// <summary>
/// 时间精度。时间串带秒 → <see cref="Second"/>；只有到分钟 → <see cref="Minute"/>。
/// 精度必须留着：统计「抽取间隔」时，分钟级记录不能当成秒级来算。
/// </summary>
public enum GachaTimePrecision
{
    Second = 0,
    Minute = 1,
}

/// <summary>
/// 一条抽卡记录。
///
/// <para>
/// 不变式：<see cref="OccurredAt"/> 一律是 UTC（<c>Offset == TimeSpan.Zero</c>）。
/// 这条由 <see cref="GachaParser"/> 在构造之前调用 <c>ToUniversalTime()</c> 保证；
/// <see cref="OriginalOffsetMinutes"/> 另存用户看到的那份偏移，两者合起来才能还原本地时间，
/// 也才能在界面上显示「当时是几点」。缺时区的输入不会被猜出来，整条直接拒绝。
/// </para>
///
/// <para>
/// <see cref="SourceId"/> 可空：来源没给记录编号时留 <c>null</c>，去重阶段据此判
/// <c>identity-ambiguous</c>（需人工核对），绝不按「卡池 + 物品 + 时间」硬合并——
/// 同一秒抽到两件同名物品是完全合法的。
/// </para>
///
/// <para>
/// <see cref="SourceNamespace"/> 是口径（<c>json-v1</c> / <c>csv-v1</c>，将来还有 OCR 批次），
/// <see cref="SourceFormat"/> 是文件形态（<c>json</c> / <c>csv</c>）；两者都参与唯一身份与溯源。
/// </para>
/// </summary>
/// <param name="SourceId">来源记录编号（可空；为空表示来源没编号）。</param>
/// <param name="RegionId">服区（由调用方确认后传入，解析器只负责原样写进记录）。</param>
/// <param name="PoolId">卡池标识，如 <c>standard</c>。</param>
/// <param name="ItemName">物品名（原文，不做大小写归一）。</param>
/// <param name="Rarity">稀有度；非法输入记 <see cref="GachaRarity.Unknown"/>。</param>
/// <param name="OccurredAt">抽取时间，已归一到 UTC（Offset=0）。</param>
/// <param name="OriginalOffsetMinutes">原始时区偏移的分钟数（如 +08:00 → 480）。</param>
/// <param name="Precision">时间串自带的精度（秒 / 分）。</param>
/// <param name="SourceNamespace">来源命名空间（口径版本），如 <c>json-v1</c>。</param>
/// <param name="SourceFormat">来源格式，如 <c>json</c> / <c>csv</c>。</param>
public sealed record GachaRecord(
    long? SourceId,
    string RegionId,
    string PoolId,
    string ItemName,
    GachaRarity Rarity,
    DateTimeOffset OccurredAt,
    int OriginalOffsetMinutes,
    GachaTimePrecision Precision,
    string SourceNamespace,
    string SourceFormat);
