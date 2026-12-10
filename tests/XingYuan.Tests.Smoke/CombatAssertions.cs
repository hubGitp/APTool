using System.Text.Json.Nodes;
using XingYuan.Core.Combat;
using XingYuan.Core.Tasks;
using XingYuan.Worker.Modules;

// 2-7 断言（第 32 组：接在 2-6 之后，编号随 Program.cs 收口时统一）：战斗决策表 —— 三槽轮换、破韧 F、血量换人、距离、失败原因、确定性。
// 决策表不看时钟也不取随机数，所以这些用例都能逐帧复现：同样的输入必须永远给同样的按键。
internal static class CombatAssertions
{
    public static void Run(Action<bool, string> check)
    {
        Defaults(check);
        Rotation(check);
        AllCooldown(check);
        Break(check);
        LowHp(check);
        Range(check);
        Determinism(check);
        Snapshot(check);
        Registry(check);
    }

    private static void Defaults(Action<bool, string> check)
    {
        var options = CombatOptions.Default;
        check(Math.Abs(options.HpSwapThreshold - 0.30) < 1e-9, $"换人阈值默认 30%：{options.HpSwapThreshold:F2}");
        check(Math.Abs(options.AttackRangeMeters - 20) < 1e-9, $"攻击距离默认 20m：{options.AttackRangeMeters}");
        check(CombatOptions.SlotCount == 3, $"技能槽固定 3 个：{CombatOptions.SlotCount}");
        check(Math.Abs(options.BreakFullGauge - 1.0) < 1e-9, "破韧满 = 1.0");
        check(CombatReasons.EnemyMissing == "enemy-missing"
              && CombatReasons.OutOfRange == "out-of-range"
              && CombatReasons.LowHpSwap == "low-hp-swap"
              && CombatReasons.AllCooldown == "all-on-cooldown"
              && CombatReasons.BreakUnavailable == "break-unavailable",
            "失败原因字面量是协议（改名等于改协议）");

        var table = new CombatDecisionTable();
        var none = table.Decide(CombatInput.Empty(10));
        check(none.Idle && none.Reason == CombatReasons.EnemyMissing && none.Key.Length == 0,
            $"没敌人 → 不按键：{none.Action}/{none.Reason}");
    }

    private static void Rotation(Action<bool, string> check)
    {
        var table = new CombatDecisionTable();

        var all = table.Decide(Input(100, slots: Cooldowns(100, 0, 0, 0)));
        check(all.Action == CombatAction.Skill && all.Key == "1" && all.Slot == 1 && all.Reason == CombatReasons.SkillReady,
            $"三槽全就绪按 1 槽：{all.Key}/{all.Reason}");

        var second = table.Decide(Input(100, slots: Cooldowns(100, 5, 0, 0)));
        check(second.Key == "2" && second.Slot == 2, $"1 槽冷却 → 落到 2 槽：{second.Key}");

        var third = table.Decide(Input(100, slots: Cooldowns(100, 5, 4, 0)));
        check(third.Key == "3" && third.Slot == 3, $"1/2 槽冷却 → 落到 3 槽：{third.Key}");

        // “按就绪时间轮转”不是“永远从 1 槽开始”：两槽都就绪时取更早就绪的那个。
        var earliest = table.Decide(Input(100, slots: new[]
        {
            new CombatSlot(1, 99.9), new CombatSlot(2, 99.1), new CombatSlot(3, 99.5),
        }));
        check(earliest.Key == "2", $"都就绪时取最早就绪的槽：{earliest.Key}");

        // 冷却中的槽绝不按：ReadyAt 比 now 大一丁点也不行。
        var boundary = table.Decide(Input(100, slots: Cooldowns(100, 0.001, 0, 0)));
        check(boundary.Key == "2", $"就绪时刻差 1ms 也算冷却：{boundary.Key}");
    }

    private static void AllCooldown(Action<bool, string> check)
    {
        var table = new CombatDecisionTable();
        var decision = table.Decide(Input(100, slots: Cooldowns(100, 3, 5, 7)));
        check(decision.Action == CombatAction.None && decision.Key.Length == 0,
            $"全冷却不空按：{decision.Action}/{decision.Key}");
        check(decision.Reason == CombatReasons.AllCooldown, $"全冷却理由：{decision.Reason}");
        check(decision.Idle && !decision.SwapCharacter, "空转帧既不按键也不换人");
    }

    private static void Break(Action<bool, string> check)
    {
        var table = new CombatDecisionTable();

        var full = table.Decide(Input(100, breakGauge: 1.0, slots: Cooldowns(100, 0, 0, 0)));
        check(full.Action == CombatAction.Break && full.Key == "F" && full.Reason == CombatReasons.Break,
            $"破韧满 → 按 F（即便技能都就绪）：{full.Key}/{full.Reason}");

        var almost = table.Decide(Input(100, breakGauge: 0.999, slots: Cooldowns(100, 0, 0, 0)));
        check(almost.Action != CombatAction.Break && almost.Key != "F",
            $"破韧不满绝不按 F：{almost.Action}/{almost.Key}");
        check(almost.Key == "1", $"破韧不满时正常打技能：{almost.Key}");

        var blocked = table.Decide(Input(100, breakGauge: 0.5, slots: Cooldowns(100, 3, 5, 7)));
        check(blocked.Action == CombatAction.None && blocked.Key.Length == 0,
            $"破韧不满 + 全冷却 → 不按：{blocked.Action}/{blocked.Key}");
        check(blocked.Reason == CombatReasons.BreakUnavailable, $"理由 = break-unavailable：{blocked.Reason}");

        // 没有破韧条（0）与“有条但没满”是两件事：前者只能等冷却。
        var noBar = table.Decide(Input(100, breakGauge: 0, slots: Cooldowns(100, 3, 5, 7)));
        check(noBar.Reason == CombatReasons.AllCooldown, $"没有破韧条 → all-on-cooldown：{noBar.Reason}");
    }

    private static void LowHp(Action<bool, string> check)
    {
        var table = new CombatDecisionTable();

        var low = table.Decide(Input(100, hp: 0.29));
        check(low.Action == CombatAction.Swap && low.SwapCharacter && low.Reason == CombatReasons.LowHpSwap,
            $"血量低于阈值 → 换人：{low.Action}/{low.Reason}");
        check(low.Key.Length == 0, "换人帧不按技能键（换人键由发键层决定）");

        // 边界：恰好等于阈值不换人（“低于 30%”才换），这条写进断言免得日后改成 <= 而没人发现。
        var edge = table.Decide(Input(100, hp: 0.30));
        check(!edge.SwapCharacter && edge.Action == CombatAction.Skill,
            $"血量恰好 30% 不换人：{edge.Action}/{edge.Reason}");
        var above = table.Decide(Input(100, hp: 0.3000001));
        check(!above.SwapCharacter, "血量略高于阈值不换人");

        var strict = new CombatDecisionTable(new CombatOptions { HpSwapThreshold = 0.5 });
        check(strict.Decide(Input(100, hp: 0.45)).SwapCharacter, "阈值可配（50% 时 45% 换人）");
        check(!strict.Decide(Input(100, hp: 0.5)).SwapCharacter, "阈值可配（50% 时恰好 50% 不换人）");

        // 优先级：没敌人 > 打不到 > 要换人。隔着 40 米换人是无意义动作。
        var farAndLow = table.Decide(Input(100, distance: 40, hp: 0.1));
        check(farAndLow.Reason == CombatReasons.OutOfRange, $"打不到时先报 out-of-range：{farAndLow.Reason}");
        var goneAndLow = table.Decide(Input(100, hp: 0.1, enemy: false));
        check(goneAndLow.Reason == CombatReasons.EnemyMissing, $"没敌人时先报 enemy-missing：{goneAndLow.Reason}");
    }

    private static void Range(Action<bool, string> check)
    {
        var table = new CombatDecisionTable();
        check(table.Decide(Input(100, distance: 20)).Action == CombatAction.Skill, "20.0m 恰好可以打");
        check(table.Decide(Input(100, distance: 20.01)).Reason == CombatReasons.OutOfRange,
            "20.01m → out-of-range");
        check(table.Decide(Input(100, distance: double.NaN)).Reason == CombatReasons.OutOfRange,
            "距离读不出（NaN）也按打不到处理");
        check(table.Decide(Input(100, enemy: false, distance: 1)).Reason == CombatReasons.EnemyMissing,
            "没敌人在 1 米也一样是 enemy-missing");
        check(table.Decide(Input(100, distance: double.PositiveInfinity)).Reason == CombatReasons.OutOfRange,
            "∞ 距离 → out-of-range");
    }

    private static void Determinism(Action<bool, string> check)
    {
        var table = new CombatDecisionTable();
        var samples = new[]
        {
            Input(100, slots: Cooldowns(100, 0, 0, 0)),
            Input(100, hp: 0.2, slots: Cooldowns(100, 1, 2, 3)),
            Input(100, breakGauge: 1, slots: Cooldowns(100, 1, 2, 3)),
            Input(100, breakGauge: 0.4, slots: Cooldowns(100, 1, 2, 3)),
            Input(100, distance: 30, slots: Cooldowns(100, 0, 0, 0)),
            Input(100, enemy: false),
        };

        var mismatched = 0;
        foreach (var sample in samples)
        {
            var first = table.Decide(sample);
            for (var i = 0; i < 100; i++)
            {
                if (!first.Equals(table.Decide(sample))) mismatched++;
            }

            if (!first.Equals(new CombatDecisionTable().Decide(sample))) mismatched++;
        }

        check(mismatched == 0, $"同输入反复算结果恒定（{samples.Length} 种局面 × 100 次）：不一致 {mismatched} 次");
        check(table.Decide(samples[0]).Equals(table.Decide(samples[0])), "两次决策逐字段相等（record 语义）");
    }

    private static void Snapshot(Action<bool, string> check)
    {
        var snapshot = CombatSnapshot.Parse("""{"enemy":true,"distance":12.5,"hp":0.85,"break":1.0,"cooldownsMs":[0,2500,0]}""");
        check(snapshot.EnemyPresent && Math.Abs(snapshot.DistanceMeters - 12.5) < 1e-9,
            $"状态快照解析：{snapshot.DistanceMeters}m hp={snapshot.HpPercent}");
        check(snapshot.CooldownsMs.Count == 3, $"三槽冷却 {snapshot.CooldownsMs.Count} 项");

        var input = snapshot.ToInput(50);
        check(Math.Abs(input.Slots[1].ReadyAtSeconds - 52.5) < 1e-9,
            $"冷却毫秒换算成绝对就绪时刻：{input.Slots[1].ReadyAtSeconds}");
        var decision = new CombatDecisionTable().Decide(input);
        check(decision.Key == "F", $"破韧满的快照 → 按 F：{decision.Key}");

        var noBreak = CombatSnapshot.Parse("""{"enemy":true,"distance":1,"hp":0.5,"cooldownsMs":[0,0,0]}""");
        check(noBreak.EnemyPresent && Math.Abs(noBreak.BreakGauge) < 1e-9, "没写 break 时按 0 处理（没有破韧条）");

        var cases = new[]
        {
            ("""{"distance":1,"hp":0.85,"cooldownsMs":[0,0,0]}""", "缺 enemy"),
            ("""{"enemy":true,"distance":1,"hp":1.5,"cooldownsMs":[0,0,0]}""", "hp 越界"),
            ("""{"enemy":true,"distance":1,"hp":0.5,"cooldownsMs":[0,0]}""", "只有两槽"),
            ("""{"enemy":true,"distance":1,"hp":0.5,"cooldownsMs":[0,-1,0]}""", "冷却为负"),
            ("""{"enemy":true,"distance":1,"hp":0.5,"break":1.5,"cooldownsMs":[0,0,0]}""", "破韧越界"),
            ("not-json", "不是 JSON"),
        };
        var rejected = 0;
        foreach (var (json, what) in cases)
        {
            try
            {
                CombatSnapshot.Parse(json);
                check(false, $"坏状态未被拒：{what}");
            }
            catch (FormatException)
            {
                rejected++;
            }
        }

        check(rejected == cases.Length, $"坏状态全部被拒：{rejected}/{cases.Length}");
    }

    private static void Registry(Action<bool, string> check)
    {
        var catalog = new TaskCatalog();
        catalog.Add(new CombatModule());
        check(catalog.Contains(CombatModule.TaskId), $"战斗任务可注册：{string.Join(",", catalog.Ids)}");

        var duplicated = false;
        try
        {
            catalog.Add(new CombatModule());
        }
        catch (InvalidOperationException)
        {
            duplicated = true;
        }

        check(duplicated, "重复 id 注册直接报错");

        var args = JsonNode.Parse("""{"stateFile":"combat-state.json","hpSwapThreshold":"45","attackRange":"12"}""");
        var built = catalog.TryBuild(CombatModule.TaskId, ProtoContext.Create(), args, out var graph);
        check(built && graph.Id == CombatModule.TaskId, "按 id 建图成功");
        check(graph.Category == TaskCategory.Realtime, $"战斗模板是实时任务：{graph.Category}");
        check(graph.Root is SequenceNode { Children.Count: 1 } root && root.Children[0].Id == "combat.loop",
            $"图的根是单节点序列：{(graph.Root as SequenceNode)?.Children.Count}");
        check(graph.Options?.Resume == ResumePolicy.NotResumable, "战斗模板声明不可续跑");

        var parsed = CombatArgs.Parse(args);
        check(Math.Abs(parsed.Options.HpSwapThreshold - 0.45) < 1e-9,
            $"hpSwapThreshold 写 45 也理解成 45%：{parsed.Options.HpSwapThreshold:F2}");
        check(Math.Abs(parsed.Options.AttackRangeMeters - 12) < 1e-9, $"attackRange 生效：{parsed.Options.AttackRangeMeters}");
        check(parsed.StatePath == "combat-state.json", $"状态源按参数走：{parsed.StatePath}");
        check(Math.Abs(CombatArgs.Parse(null).Options.HpSwapThreshold - 0.30) < 1e-9, "缺参数时阈值回到默认 30%");
    }

    private static CombatInput Input(
        double now,
        double distance = 8,
        double hp = 1.0,
        double breakGauge = 0,
        bool enemy = true,
        CombatSlot[]? slots = null)
        => new(now, enemy, distance, hp, breakGauge, slots ?? Cooldowns(now, 0, 0, 0));

    /// <summary>把“冷却秒数”换算成绝对就绪时刻：决策表只认绝对时刻，不认还剩多久。</summary>
    private static CombatSlot[] Cooldowns(double now, double first, double second, double third) =>
        new[] { new CombatSlot(1, now + first), new CombatSlot(2, now + second), new CombatSlot(3, now + third) };
}
