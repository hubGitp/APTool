using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

// 1-4 深审补的断言（第 19 组）：确认闸的时序、遮挡不清行号、上移放行、点击后退避、首轮扫描。
// 每条都对应一个真机上会静默漏掉物品的缺陷，不写成断言就只能靠碰运气复现。
internal static class PickupScrollAssertions
{
    public static void Run(Action<bool, string> check)
    {
        var set = PickupFixtures.BuildSet();
        StaleFrameWaits(check, set);
        PostClickFrameConfirms(check, set);
        OcclusionKeepsRows(check, set);
        ShiftedRowClickable(check, set);
        ClickedBacksOff(check, set);
        FirstRoundScans(check, set);
    }

    // 用“点击之前采到的帧”确认，必须判等待：判成 unconfirmed 的话那行留在记忆里，这件东西整局漏掉。
    private static void StaleFrameWaits(Action<bool, string> check, InteractTemplateSet set)
    {
        using var pool = new FramePool(4);
        var runner = new PickupRunner(set, PickupFixtures.Band, limits: new PickupLimits(3, 20));
        var old = Clock.NowTicks() - Clock.MsToTicks(200);
        var clicked = runner.Tick(PickupFixtures.FrameAt(pool, old, (0, "loot.core")), _ => { });
        check(clicked.Kind == PickupKind.Clicked, $"先点一下：{clicked.Kind}/{clicked.Reason}");

        var stale = runner.Tick(PickupFixtures.FrameAt(pool, old, (0, "loot.core")), _ => check(false, "等新帧时不该再点"));
        check(stale.Kind == PickupKind.Idle && stale.Reason == PickupReasons.WaitingFrame, $"同帧确认要等新帧：{stale.Kind}/{stale.Reason}");
        check(runner.Unconfirmed == 0 && runner.Confirmed == 0, $"等新帧不算确认结果：conf={runner.Confirmed} unconf={runner.Unconfirmed}");
    }

    // 另一半：点击完成之后采的帧必须能正常确认（否则每次点击都要等到超时）。
    private static void PostClickFrameConfirms(Action<bool, string> check, InteractTemplateSet set)
    {
        using var pool = new FramePool(4);
        var runner = new PickupRunner(set, PickupFixtures.Band, limits: new PickupLimits(3, 20));
        runner.Tick(PickupFixtures.FrameAt(pool, Clock.NowTicks(), (0, "loot.core")), _ => { });
        var fresh = Clock.NowTicks() + Clock.MsToTicks(200);
        var tick = runner.Tick(PickupFixtures.FrameAt(pool, fresh), _ => check(false, "确认阶段不该再点"));
        check(tick.Kind == PickupKind.Confirmed && tick.Reason == PickupReasons.RowGone, $"点击后的帧能确认：{tick.Kind}/{tick.Reason}");
    }

    // 半遮挡是“看不清”，不是“行没了”：不能据此挪动行号记忆，也不能重复点。
    private static void OcclusionKeepsRows(Action<bool, string> check, InteractTemplateSet set)
    {
        using var pool = new FramePool(4);
        var runner = new PickupRunner(set, PickupFixtures.Band, limits: new PickupLimits(3, 20, 0));
        runner.Tick(PickupFixtures.Frame(pool, (1, "loot.ore")), _ => { });
        var blocked = runner.Tick(PickupFixtures.FrameOccluded(pool, 1, "loot.ore"), _ => check(false, "遮挡不是确认，也不该再点"));
        check(blocked.Kind == PickupKind.Unconfirmed, $"遮挡只算没确认：{blocked.Kind}/{blocked.Reason}");
        check(runner.DoneRows.Count == 1 && runner.DoneRows.Contains(1), $"遮挡后行号没被挪动：{string.Join(",", runner.DoneRows)}");

        var back = runner.Tick(PickupFixtures.Frame(pool, (1, "loot.ore")), _ => check(false, "已处理行不该再点"));
        check(back.Kind == PickupKind.Rejected && back.Reason == PickupReasons.RowDone, $"遮挡恢复后仍不重点：{back.Reason}");
    }

    // 取走一行后下面的行上移：同一行号站着新图标时必须能点，否则每取一件漏点一件。
    private static void ShiftedRowClickable(Action<bool, string> check, InteractTemplateSet set)
    {
        using var pool = new FramePool(4);
        var runner = new PickupRunner(set, PickupFixtures.Band, limits: new PickupLimits(3, 20, 0));
        var clicks = 0;
        runner.Tick(PickupFixtures.Frame(pool, (2, "interact.cook"), (3, "loot.herb")), _ => { });
        var gone = runner.Tick(PickupFixtures.Frame(pool, (2, "loot.herb")), _ => { });
        check(gone.Kind == PickupKind.Confirmed && gone.Reason == PickupReasons.RowGone, $"换了图标即确认并上移：{gone.Kind}/{gone.Reason}");
        var next = runner.Tick(PickupFixtures.Frame(pool, (2, "loot.herb")), _ => clicks++);
        check(next.Kind == PickupKind.Clicked && next.Target?.RowIndex == 2, $"上移进来的行可以点：{next.Kind}/{next.Target?.TemplateId}");
        check(clicks == 1, $"上移的行只点这一次：{clicks}");
    }

    // 点完必须退避：不退的话 20 次点击能挤进同一帧，确认全部落空。
    private static void ClickedBacksOff(Action<bool, string> check, InteractTemplateSet set)
    {
        using var pool = new FramePool(4);
        var runner = new PickupRunner(set, PickupFixtures.Band, limits: new PickupLimits(3, 20, 0));
        var tick = runner.Tick(PickupFixtures.Frame(pool, (0, "loot.fish")), _ => { });
        check(tick.Kind == PickupKind.Clicked && tick.ShouldBackoff, $"点完要退避一等：{tick.Kind}/{tick.ShouldBackoff}");
        check(!tick.IsConfirmation, "Clicked 不是确认结果");
    }

    // MaxRounds=1 必须真的扫过一轮（旧写法一次没扫就收工）。
    private static void FirstRoundScans(Action<bool, string> check, InteractTemplateSet set)
    {
        using var pool = new FramePool(4);
        var runner = new PickupRunner(set, PickupFixtures.Band, limits: new PickupLimits(5, 1, 0));
        var first = runner.Tick(PickupFixtures.Frame(pool), _ => check(false, "空帧不该点击"));
        var rounds = runner.Rounds;
        var second = runner.Tick(PickupFixtures.Frame(pool), _ => check(false, "空帧不该点击"));
        check(first.Kind == PickupKind.Rejected && rounds == 1, $"MaxRounds=1 也扫了一轮：{first.Kind}/rounds={rounds}");
        check(second.Kind == PickupKind.Finished && second.Reason == "max-rounds:1", $"第二轮才收工：{second.Reason}");
    }
}
