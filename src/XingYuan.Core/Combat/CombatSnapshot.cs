using System.Text.Json.Nodes;

namespace XingYuan.Core.Combat;

/// <summary>
/// 外部战斗状态快照。真机状态源（1-8 定位器 + 血量/破韧识别）还没接，本批先认一份 JSON：
/// <c>{"enemy":true,"distance":12.5,"hp":0.85,"break":1.0,"cooldownsMs":[0,2500,0]}</c>。
///
/// <para>
/// 为什么不把状态硬编进任务：决策表要能吃“任意时刻的战斗状态”，只有状态是外部喂进来的，
/// 同一张表才能被 20 种局面反复推演；真机状态源到位后只换这一个文件，决策表一行不动。
/// 解析失败一律抛 <see cref="FormatException"/>，调用方据此报明确失败，不猜默认值。
/// </para>
/// </summary>
public sealed record CombatSnapshot(
    bool EnemyPresent,
    double DistanceMeters,
    double HpPercent,
    double BreakGauge,
    IReadOnlyList<double> CooldownsMs)
{
    /// <summary>槽位数固定 3：1/2/3 三个技能键各一槽。</summary>
    public static CombatSnapshot Parse(string json)
    {
        try
        {
            return ParseCore(json);
        }
        catch (FormatException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new FormatException("combat-state: " + ex.Message, ex);
        }
    }

    public static CombatSnapshot Load(string path) => Parse(File.ReadAllText(path));

    /// <summary>把快照换算成决策表输入：时间由调用方给，冷却毫秒换算成绝对就绪时刻。</summary>
    public CombatInput ToInput(double nowSeconds)
    {
        var slots = new CombatSlot[CooldownsMs.Count];
        for (var i = 0; i < slots.Length; i++) slots[i] = new CombatSlot(i + 1, nowSeconds + CooldownsMs[i] / 1000.0);
        return new CombatInput(nowSeconds, EnemyPresent, DistanceMeters, HpPercent, BreakGauge, slots);
    }

    private static CombatSnapshot ParseCore(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) throw new FormatException("combat-state: 空文件");

        var root = JsonNode.Parse(json)?.AsObject() ?? throw new FormatException("combat-state: 不是对象");
        var enemy = Bool(root, "enemy") ?? throw new FormatException("combat-state: 缺少 enemy");
        var distance = Number(root, "distance") ?? throw new FormatException("combat-state: 缺少 distance");
        var hp = Number(root, "hp") ?? throw new FormatException("combat-state: 缺少 hp");
        var breakGauge = Number(root, "break") ?? 0;
        if (hp is < 0 or > 1) throw new FormatException($"combat-state: hp 必须在 0~1，实得 {hp}");
        if (breakGauge is < 0 or > 1) throw new FormatException($"combat-state: break 必须在 0~1，实得 {breakGauge}");
        if (distance < 0) throw new FormatException($"combat-state: distance 不能为负，实得 {distance}");

        var array = root["cooldownsMs"]?.AsArray() ?? throw new FormatException("combat-state: 缺少 cooldownsMs");
        if (array.Count != CombatOptions.SlotCount)
        {
            throw new FormatException($"combat-state: cooldownsMs 需要 {CombatOptions.SlotCount} 项（1/2/3 槽），实得 {array.Count}");
        }

        var cooldowns = new double[array.Count];
        for (var i = 0; i < cooldowns.Length; i++)
        {
            var value = array[i]?.GetValue<double>() ?? throw new FormatException($"combat-state: cooldownsMs[{i}] 不是数字");
            if (value < 0) throw new FormatException($"combat-state: cooldownsMs[{i}] 不能为负，实得 {value}");
            cooldowns[i] = value;
        }

        return new CombatSnapshot(enemy, distance, hp, breakGauge, cooldowns);
    }

    private static bool? Bool(JsonObject root, string key) => root[key] is JsonNode node ? node.GetValue<bool>() : null;

    private static double? Number(JsonObject root, string key) => root[key] is JsonNode node ? node.GetValue<double>() : null;
}
