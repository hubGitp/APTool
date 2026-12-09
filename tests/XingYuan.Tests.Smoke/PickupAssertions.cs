using XingYuan.Core;
using XingYuan.Core.Frames;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

// 1-4 Core 断言（第 18 组）：20 类模板闭环。
// 硬断言都放在合成帧上——真机截图没到位时，只有这里能证明“看得对、点得准、点了不重复”成立。
internal static class PickupAssertions
{
    public static void Run(Action<bool, string> check)
    {
        var set = PickupFixtures.BuildSet();
        Templates(check, set);
        SelfMatch(check, set);
        Separation(check, set);
        Matrix(check, set);
        Confirmation(check, set);
        Drift(check, set);
        Occlusion(check, set);
        Geometry(check);
        Json(check, set);
        Policy(check, set);
        Limits(check, set);
    }

    private static void Templates(Action<bool, string> check, InteractTemplateSet set)
    {
        check(set.Count == 20, $"模板 20 类：实际 {set.Count}");
        check(set.Blacklist.Count == 3, $"黑名单 3 类：实际 {set.Blacklist.Count}");
        check(set.Band == PickupFixtures.Band, "模板集自带条带");
        check(Math.Abs(set.Threshold - InteractTemplateSet.DefaultThreshold) < 1e-9, "默认阈值 0.82");
        check(set.Templates.All(t => t.Gray.Length == SceneAnchorSet.GridWidth * SceneAnchorSet.GridHeight), "每类模板都是 32×18");
        check(set.Templates.All(t => t.Std > 20), "模板方差足够（否则不可区分）");
        check(InteractTemplateSet.IsLootId("loot.core") && !InteractTemplateSet.IsLootId("interact.talk"), "loot. 前缀即掉落图标");
        check(set.Templates.Count(t => InteractTemplateSet.IsLootId(t.Id)) == 6, "掉落类 6 个");
    }

    private static void SelfMatch(Action<bool, string> check, InteractTemplateSet set)
    {
        using var pool = new FramePool(4);
        var ok = 0;
        var worst = 1.0;
        foreach (var icon in PickupFixtures.Icons)
        {
            foreach (var row in new[] { 0, 4, 9 })
            {
                var frame = PickupFixtures.Frame(pool, (row, icon));
                var best = set.Scan(frame, PickupFixtures.Band).First(c => c.RowIndex == row);
                if (best.TemplateId != icon) continue;
                worst = Math.Min(worst, best.Score);
                if (best.Score > 0.995) ok++;
            }
        }

        check(ok == 60, $"20 类 × 3 行自匹配全中：{ok}/60（最低 {worst:F4}）");
    }

    private static void Separation(Action<bool, string> check, InteractTemplateSet set)
    {
        using var pool = new FramePool(4);
        var max = -1.0;
        var pair = "-";
        foreach (var icon in PickupFixtures.Icons)
        {
            var sample = SceneAnchorSet.SampleGrid(PickupFixtures.Frame(pool, (0, icon)), PickupFixtures.Band.RowRect(0));
            foreach (var other in set.Templates)
            {
                if (other.Id == icon) continue;
                var score = SceneAnchorSet.Similarity(sample, other.Gray, other.Mean, other.Std);
                if (score <= max) continue;
                max = score;
                pair = $"{icon}↔{other.Id}";
            }
        }

        // 异类最高分必须远低于阈值，否则“20 类”只是名字上的 20 类。
        check(max < 0.72, $"异类最高相似度 {max:F3} < 0.72（{pair}）");
    }

    private static void Matrix(Action<bool, string> check, InteractTemplateSet set)
    {
        using var pool = new FramePool(4);
        var hit = 0;
        var refused = 0;
        var inside = 0;
        var miss = new List<string>();
        var wrong = new List<string>();
        foreach (var icon in PickupFixtures.Icons)
        {
            for (var row = 0; row < PickupFixtures.Band.RowCount; row++)
            {
                var runner = new PickupRunner(set, PickupFixtures.Band, limits: new PickupLimits(MaxClicks: 1, MaxRounds: 10, ConfirmSettleMs: 0));
                Vec2? clicked = null;
                var tick = runner.Tick(PickupFixtures.Frame(pool, (row, icon)), p => clicked = p);
                if (PickupFixtures.Blacklisted.Contains(icon))
                {
                    if (tick.Kind == PickupKind.Rejected && tick.Reason == PickupReasons.Blacklisted && clicked is null) refused++;
                    else wrong.Add($"{icon}@{row}={tick.Kind}/{tick.Reason}");
                    continue;
                }

                if (tick.Kind == PickupKind.Clicked && tick.Target?.TemplateId == icon && tick.Target?.RowIndex == row) hit++;
                else miss.Add($"{icon}@{row}={tick.Kind}/{tick.Reason}");
                if (clicked is { } point && AtRowCenter(point, row)) inside++;
            }
        }

        check(hit == 170, $"白名单 17 类 × 10 行零漏按：{hit}/170 {Head(miss)}");
        check(refused == 30, $"黑名单 3 类 × 10 行零误点：{refused}/30 {Head(wrong)}");
        check(inside == 170, $"170 次点击坐标都在目标行中心：{inside}/170");
    }

    private static void Confirmation(Action<bool, string> check, InteractTemplateSet set)
    {
        using var pool = new FramePool(4);

        var gone = new PickupRunner(set, PickupFixtures.Band, limits: new PickupLimits(3, 20, 0));
        gone.Tick(PickupFixtures.Frame(pool, (0, "loot.core")), _ => { });
        var goneTick = gone.Tick(PickupFixtures.Frame(pool), _ => check(false, "确认阶段不该再点"));
        check(goneTick.Kind == PickupKind.Confirmed && goneTick.Reason == PickupReasons.RowGone, $"行消失即确认：{goneTick.Reason}");

        var stayed = new PickupRunner(set, PickupFixtures.Band, limits: new PickupLimits(3, 20, 0));
        stayed.Tick(PickupFixtures.Frame(pool, (0, "interact.talk")), _ => { });
        var stayedTick = stayed.Tick(PickupFixtures.Frame(pool, (0, "interact.talk")), _ => check(false, "确认阶段不该再点"));
        check(stayedTick.Kind == PickupKind.Unconfirmed && stayedTick.Reason == PickupReasons.ConfirmFailed, $"画面没变记 unconfirmed：{stayedTick.Reason}");
        check(stayed.Confirmed == 0 && stayed.Unconfirmed == 1, "unconfirmed 计数只加一次");

        var loot = new PickupRunner(set, PickupFixtures.Band, limits: new PickupLimits(3, 20, 0));
        loot.Tick(PickupFixtures.Frame(pool, (0, "interact.talk")), _ => { });
        var lootTick = loot.Tick(PickupFixtures.Frame(pool, (0, "interact.talk"), (1, "loot.drop")), _ => check(false, "确认阶段不该再点"));
        check(lootTick.Kind == PickupKind.Confirmed && lootTick.Reason == PickupReasons.LootGrew, $"掉落图标变多也算确认：{lootTick.Reason}");

        // 未确认的行留在记忆里就不再点；真正的“上移放行”由 PickupScrollAssertions 单独验。
        var again = new PickupRunner(set, PickupFixtures.Band, limits: new PickupLimits(3, 20, 0));
        again.Tick(PickupFixtures.Frame(pool, (2, "interact.cook")), _ => { });
        var noChange = again.Tick(PickupFixtures.Frame(pool, (2, "interact.cook")), _ => check(false, "确认阶段不该再点"));
        check(noChange.Kind == PickupKind.Unconfirmed, $"同一图标还在就是没确认：{noChange.Kind}");
        var repeat = again.Tick(PickupFixtures.Frame(pool, (2, "interact.cook")), _ => check(false, "未确认的行不该再点"));
        check(repeat.Kind == PickupKind.Rejected && repeat.Reason == PickupReasons.RowDone, $"未确认的行仍记已处理：{repeat.Reason}");
    }

    private static void Drift(Action<bool, string> check, InteractTemplateSet set)
    {
        using var pool = new FramePool(4);
        var runner = new PickupRunner(set, PickupFixtures.Band, limits: new PickupLimits(1, 5, 0));
        var tick = runner.Tick(PickupFixtures.FrameDim(pool, 5, "loot.ore", 0.55), _ => { });
        check(tick.Kind == PickupKind.Clicked && tick.Target?.RowIndex == 5, $"整体变暗 45% 仍认得出来：{tick.Kind}/{tick.Target?.TemplateId}");
    }

    private static void Occlusion(Action<bool, string> check, InteractTemplateSet set)
    {
        using var pool = new FramePool(4);
        var frame = PickupFixtures.FrameOccluded(pool, 3, "loot.chest");
        var candidate = set.Scan(frame, PickupFixtures.Band).First(c => c.RowIndex == 3);
        // 只露一半：分数掉到 0.4 上下，仍明显高于“异类最高 0.151”——说明它真是半个图标，
        // 而不是对不上。阈值 0.82 就在这里挡住：半遮挡的行一律不点。
        check(candidate.Score > 0.25 && candidate.Score < set.Threshold,
            $"半遮挡分数 {candidate.Score:F3}（高于异类 0.151、低于阈值 {set.Threshold:F2}）");

        var runner = new PickupRunner(set, PickupFixtures.Band, limits: new PickupLimits(1, 5, 0));
        var tick = runner.Tick(frame, _ => check(false, "半遮挡行不该点"));
        check(tick.Kind == PickupKind.Rejected && tick.Reason == PickupReasons.LowScore, $"半遮挡不点：{tick.Reason}");

        var full = PickupFixtures.Frame(pool, (3, "loot.chest"));
        check(set.Scan(full, PickupFixtures.Band).First(c => c.RowIndex == 3).Score > 0.99, "同一图标没被遮时仍是 1.00（对照）");
    }

    private static void Geometry(Action<bool, string> check)
    {
        var band = PickupFixtures.Band;
        check(band.RowCount == 10, $"条带 10 行：{band.RowCount}");
        check(band.RowAt(300) == 0 && band.RowAt(371) == 1 && band.RowAt(299) == -1 && band.RowAt(660) == -1, "参考 Y → 行号");
        check(band.IsValid && !new InteractionBand(0, 0, 0, 0, 0).IsValid && !new InteractionBand(1800, 300, 380, 360, 36).IsValid, "非法条带被识别");
        check(InteractionBand.TryParse("1520,300,380,360,36", out var parsed) && parsed == InteractionBand.Default, "条带文本解析");
        check(!InteractionBand.TryParse("1520,300,380", out _) && !InteractionBand.TryParse(null, out _) && !InteractionBand.TryParse("a,b,c,d,e", out _), "条带文本坏数据被拒");
        check(band.RowRect(0) == new RectI(1520, 300, 380, 36) && band.RowRect(2).Y == 372, "行矩形按行高堆叠");

        var candidate = new InteractionCandidate("loot.core", 2, 1.0, band.RowRect(2));
        var hd = candidate.FrameCenter(PickupFixtures.Meta());
        var qhd = candidate.FrameCenter(new FrameMeta(0, 0, new RectI(0, 0, 1440, 810), 1440, 810, 1440 * 3, PixelFormat.Bgr24));
        check(Math.Abs(hd.X - 1710) < 1e-6 && Math.Abs(hd.Y - 390) < 1e-6, $"1080p 行中心 = ({hd.X},{hd.Y})");
        check(Math.Abs(qhd.X - hd.X * 0.75) < 1e-6 && Math.Abs(qhd.Y - hd.Y * 0.75) < 1e-6, $"1440×810 行中心等比缩到 ({qhd.X},{qhd.Y})");
    }

    private static void Json(Action<bool, string> check, InteractTemplateSet set)
    {
        var json = set.ToJson();
        var round = InteractTemplateSet.Parse(json);
        check(round.Count == set.Count && round.Blacklist.Count == set.Blacklist.Count, "JSON 往返：模板数/黑名单数一致");
        check(round.Band == set.Band && Math.Abs(round.Threshold - set.Threshold) < 1e-9, "JSON 往返：条带与阈值一致");
        check(round.Source == "synthetic-v1", $"JSON 往返：来源标记 {round.Source}");
        check(set.Templates.All(t => round.Find(t.Id) is { } other && other.Gray.SequenceEqual(t.Gray)), "JSON 往返：灰度逐字节一致");

        var cases = new (string Text, string What)[]
        {
            ("{\"version\":2,\"templates\":[]}", "版本不对"),
            ("{\"version\":1}", "缺 templates"),
            ("{\"version\":1,\"templates\":[]}", "模板为空"),
            ("{\"version\":1,\"templates\":[{\"id\":\"a\",\"gray\":\"AA==\"}]}", "灰度长度不对"),
            ("{\"version\":1,\"templates\":[{\"id\":\"a\",\"gray\":\"!!!\"}]}", "base64 非法"),
            (json.Replace("[\"guard.exit\",", "[\"guard.nope\","), "黑名单名字拼错"),
            ("not-json", "不是 JSON"),
        };
        var rejected = 0;
        foreach (var (text, what) in cases)
        {
            try
            {
                InteractTemplateSet.Parse(text);
                check(false, $"坏数据未被拒：{what}");
            }
            catch (FormatException)
            {
                rejected++;
            }
            catch (Exception ex)
            {
                check(false, $"坏数据抛了 {ex.GetType().Name} 而不是 FormatException：{what}");
            }
        }

        check(rejected == cases.Length, $"7 种坏数据全部被拒：{rejected}/{cases.Length}");
    }

    private static void Policy(Action<bool, string> check, InteractTemplateSet set)
    {
        var policy = new PickupPolicy(set);
        var band = PickupFixtures.Band;
        var done = new HashSet<int> { 1 };
        check(policy.Decide(Array.Empty<InteractionCandidate>(), done, band).Reason == PickupReasons.NoCandidates, "空候选 → no-candidates");
        check(policy.Decide(new[] { new InteractionCandidate("unknown.icon", 2, 1.0, band.RowRect(2)) }, done, band).Reason == PickupReasons.NotWhitelisted, "未登记模板 → not-whitelisted");
        check(policy.Decide(new[] { new InteractionCandidate("loot.core", 2, 0.5, band.RowRect(2)) }, done, band).Reason == PickupReasons.LowScore, "低分 → low-score");
        check(policy.Decide(new[] { new InteractionCandidate("loot.core", 1, 1.0, band.RowRect(1)) }, done, band).Reason == PickupReasons.RowDone, "已处理行 → row-done");
        check(policy.Decide(new[] { new InteractionCandidate("loot.core", 99, 1.0, band.RowRect(2)) }, done, band).Reason == PickupReasons.OutOfBand, "行号越界 → out-of-band");
        check(policy.Decide(new[] { new InteractionCandidate("guard.exit", 2, 0.99, band.RowRect(2)) }, new HashSet<int>(), band).Reason == PickupReasons.Blacklisted, "黑名单 → blacklisted");

        var mixed = policy.Decide(
            new[]
            {
                new InteractionCandidate("guard.wallet", 2, 0.99, band.RowRect(2)),
                new InteractionCandidate("loot.ore", 4, 0.95, band.RowRect(4)),
            },
            new HashSet<int>(),
            band);
        check(mixed.Click && mixed.Target?.TemplateId == "loot.ore", $"黑名单让路但不误点：选中 {mixed.Target?.TemplateId}");

        var strict = new PickupPolicy(set, 0.95);
        check(Math.Abs(strict.MinScore - 0.95) < 1e-9, "阈值可被参数抬高");
        check(new PickupPolicy(set, 5.0).MinScore <= InteractTemplateSet.MaxThreshold, "阈值被夹到上限");
    }

    private static void Limits(Action<bool, string> check, InteractTemplateSet set)
    {
        using var pool = new FramePool(4);
        var runner = new PickupRunner(set, PickupFixtures.Band, limits: new PickupLimits(MaxClicks: 2, MaxRounds: 50, ConfirmSettleMs: 0));
        var clicks = 0;
        var kinds = new List<PickupKind>();
        for (var i = 0; i < 6 && !runner.Finished; i++)
        {
            var frame = i == 0 ? PickupFixtures.Frame(pool, (0, "loot.core")) : PickupFixtures.Frame(pool, (2, "loot.herb"));
            kinds.Add(runner.Tick(frame, _ => clicks++).Kind);
        }

        check(clicks == 2 && runner.Finished, $"maxClicks=2 到点收工：clicks={clicks} finished={runner.Finished}");
        check(kinds[1] == PickupKind.Confirmed, $"点完先确认再下一行：{string.Join(",", kinds)}");
        // rows 是“当前还在记忆里的行数”：取走一行会让它下面的行号整体上移，标签数不等于点过几件。
        check(runner.Summary.Contains("clicks=2") && runner.Summary.Contains("confirmed=1") && runner.Summary.Contains("rows=1"), $"汇总字段可解析：{runner.Summary}");

        // MaxRounds=N 给足 N 轮扫描（旧写法 N=1 时一次没扫就收工）。
        var idle = new PickupRunner(set, PickupFixtures.Band, limits: new PickupLimits(MaxClicks: 5, MaxRounds: 2, ConfirmSettleMs: 0));
        var first = idle.Tick(PickupFixtures.Frame(pool), _ => check(false, "空帧不该点击"));
        var second = idle.Tick(PickupFixtures.Frame(pool), _ => check(false, "空帧不该点击"));
        var third = idle.Tick(PickupFixtures.Frame(pool), _ => check(false, "空帧不该点击"));
        check(first.Kind == PickupKind.Rejected && first.Reason == PickupReasons.LowScore, $"空帧只报 low-score：{first.Reason}");
        check(second.Kind == PickupKind.Rejected && idle.RejectedRounds == 2, $"maxRounds=2 先扫满两轮：{second.Kind}/{idle.RejectedRounds}");
        check(third.Kind == PickupKind.Finished && third.Reason == "max-rounds:2", $"第 N+1 轮才收工：{third.Reason}");
    }

    private static bool AtRowCenter(Vec2 point, int row)
    {
        var rect = PickupFixtures.Band.RowRect(row);
        return Math.Abs(point.X - (rect.X + rect.Width / 2.0)) <= 0.5
               && Math.Abs(point.Y - (rect.Y + rect.Height / 2.0)) <= 0.5;
    }

    private static string Head(List<string> items) => items.Count == 0 ? "" : $"首个失败 {items[0]}（共 {items.Count}）";
}
