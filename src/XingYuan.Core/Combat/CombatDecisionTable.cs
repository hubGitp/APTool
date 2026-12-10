using System.Globalization;

namespace XingYuan.Core.Combat;

/// <summary>本帧该做什么。<see cref="None"/> 表示不按键（原因在 <see cref="CombatDecision.Reason"/>）。</summary>
public enum CombatAction
{
    None = 0,

    /// <summary>按技能槽（<see cref="CombatDecision.Slot"/> 1/2/3）。</summary>
    Skill = 1,

    /// <summary>按破韧键 F。</summary>
    Break = 2,

    /// <summary>换人（血量低于阈值）。</summary>
    Swap = 3,
}

/// <summary>战斗不按键的理由字面量。日志、台账、断言都读这几串，改名等于改协议。</summary>
public static class CombatReasons
{
    /// <summary>视野里没有敌人（或状态源没给出敌人）。</summary>
    public const string EnemyMissing = "enemy-missing";

    /// <summary>敌人超出攻击距离。</summary>
    public const string OutOfRange = "out-of-range";

    /// <summary>血量低于换人阈值：先换人再打。</summary>
    public const string LowHpSwap = "low-hp-swap";

    /// <summary>破韧条满，按 F。</summary>
    public const string Break = "break";

    /// <summary>按了某个技能槽。</summary>
    public const string SkillReady = "skill-ready";

    /// <summary>三槽全在冷却：本帧不空按。</summary>
    public const string AllCooldown = "all-on-cooldown";

    /// <summary>有破韧条但没满、且技能也都在冷却：只能等。</summary>
    public const string BreakUnavailable = "break-unavailable";
}

/// <summary>一个技能槽：槽号 1/2/3 + 就绪时刻（秒，由调用方提供的时钟口径）。</summary>
public readonly record struct CombatSlot(int Index, double ReadyAtSeconds)
{
    public bool Ready(double nowSeconds) => ReadyAtSeconds <= nowSeconds;
}

/// <summary>战斗决策表的输入快照。一个字段都不来自本类自己读的时钟或内存：全部由调用方传入。</summary>
public readonly record struct CombatInput(
    double NowSeconds,
    bool EnemyPresent,
    double DistanceMeters,
    double HpPercent,
    double BreakGauge,
    IReadOnlyList<CombatSlot> Slots)
{
    public static CombatInput Empty(double nowSeconds) =>
        new(nowSeconds, false, double.PositiveInfinity, 1.0, 0, Array.Empty<CombatSlot>());
}

/// <summary>
/// 本帧决策。<see cref="Key"/> 是要按的键（"1"/"2"/"3"/"F"，不按键时为空串）：
/// 决策表只产出“按什么、为什么”，不碰输入后端——发不发由调用方决定。
/// </summary>
public readonly record struct CombatDecision(
    CombatAction Action,
    string Key,
    int Slot,
    bool SwapCharacter,
    string Reason)
{
    public bool Idle => Action == CombatAction.None;

    public static readonly CombatDecision None = new(CombatAction.None, string.Empty, 0, false, string.Empty);
}

/// <summary>调参。默认值即产品值，改这里等于改行为，需要同步评审文档。</summary>
public sealed record CombatOptions
{
    /// <summary>三槽技能轮换：1/2/3 槽（键位与槽号一致）。</summary>
    public const int SlotCount = 3;

    /// <summary>换人阈值（血量比例 0..1）。默认 30%：低于它先换人，不硬打。</summary>
    public double HpSwapThreshold { get; init; } = 0.30;

    /// <summary>攻击距离（米）。超出就是 out-of-range，按了也白按。</summary>
    public double AttackRangeMeters { get; init; } = 20.0;

    /// <summary>破韧条满的判据（比例 1.0 = 满）。</summary>
    public double BreakFullGauge { get; init; } = 1.0;

    public static CombatOptions Default { get; } = new();
}

/// <summary>
/// 2-7 战斗模板的核心：一张纯决策表。
///
/// <para>
/// 输入只有“当前槽位冷却 / 破韧状态 / 血量 / 距离 / 有没有敌人”，输出只有“本帧按什么键、为什么”。
/// 不看时钟、不取随机数、不碰输入：时间由调用方传 <see cref="CombatInput.NowSeconds"/>。
/// 所以同一份输入连算两次必须逐字段相同（<c>CombatAssertions</c> 就是在守这条）。
/// </para>
///
/// <para>
/// 优先级不是随便排的：没敌人 > 打不到 > 要换人 > 破韧满 > 技能就绪 > 只能等。
/// 破韧排在最前会拿 F 顶掉血量保护，换人排在距离后面才会出现“隔着 40 米换人”这种无意义动作。
/// </para>
/// </summary>
public sealed class CombatDecisionTable
{
    private readonly CombatOptions _options;

    public CombatDecisionTable(CombatOptions? options = null) => _options = options ?? CombatOptions.Default;

    public CombatOptions Options => _options;

    public CombatDecision Decide(in CombatInput state)
    {
        if (!state.EnemyPresent) return new CombatDecision(CombatAction.None, string.Empty, 0, false, CombatReasons.EnemyMissing);

        if (!(state.DistanceMeters <= _options.AttackRangeMeters))
        {
            // 距离是 NaN 时也要落到 out-of-range（而不是当成 0 米贴脸打）。
            return new CombatDecision(CombatAction.None, string.Empty, 0, false, CombatReasons.OutOfRange);
        }

        // 边界明确：恰好等于阈值不换人（"低于 30%" 才是 30% 以下），换人不带回旋余地。
        if (state.HpPercent < _options.HpSwapThreshold)
        {
            return new CombatDecision(CombatAction.Swap, string.Empty, 0, true, CombatReasons.LowHpSwap);
        }

        if (state.BreakGauge >= _options.BreakFullGauge)
        {
            return new CombatDecision(CombatAction.Break, "F", 0, false, CombatReasons.Break);
        }
        var slot = NextReadySlot(state);
        if (slot is { } ready)
        {
            return new CombatDecision(CombatAction.Skill, KeyOf(ready.Index), ready.Index, false, CombatReasons.SkillReady);
        }

        // 有破韧条但没满：说清“F 现在按不了”，比一句 all-on-cooldown 好排错。
        if (state.BreakGauge > 0)
        {
            return new CombatDecision(CombatAction.None, string.Empty, 0, false, CombatReasons.BreakUnavailable);
        }

        return new CombatDecision(CombatAction.None, string.Empty, 0, false, CombatReasons.AllCooldown);
    }

    /// <summary>
    /// 轮转口径：在就绪的槽里取“最早就绪”的那个（同一时刻就绪时取槽号小的）。
    /// 这样三槽全就绪按 1 槽，1 槽冷却自动落到 2 槽，且同一份输入永远给同一个答案。
    /// </summary>
    private CombatSlot? NextReadySlot(in CombatInput state)
    {
        CombatSlot? best = null;
        foreach (var slot in state.Slots)
        {
            if (slot.Index < 1 || slot.Index > CombatOptions.SlotCount) continue;
            if (!slot.Ready(state.NowSeconds)) continue;
            if (best is not { } current) best = slot;
            else if (slot.ReadyAtSeconds < current.ReadyAtSeconds
                     || (Math.Abs(slot.ReadyAtSeconds - current.ReadyAtSeconds) < 1e-9 && slot.Index < current.Index)) best = slot;
        }

        return best;
    }

    private static string KeyOf(int slot) => slot switch
    {
        1 => "1",
        2 => "2",
        3 => "3",
        _ => slot.ToString(CultureInfo.InvariantCulture),
    };
}
