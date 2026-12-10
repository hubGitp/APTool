using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

// 第 26 组断言（1-13）：M2 遗留的三条“看得见却不敢动”的判据。
// 这三条不是新功能，而是把已有的确认心跳/点击确认从“只在理想时序下有效”变成“低帧率、画面冻结、
// 页面不再变化时也成立”。每组都同时验两个方向：该开的时候开，不该开的时候绝不开。
internal static class M2SemanticsAssertions
{
    public static void Run(Action<bool, string> check)
    {
        IdleInterval(check);
        ResumeEvidence(check);
        PickupConfirmTimeout(check);
        DialogConfirmTimeout(check);
    }

    private static long T(int ms) => ms * TimeSpan.TicksPerMillisecond;

    /// <summary>判据一：没有新帧时的轮询上限——低帧率档不许把确认心跳节流成锯齿。</summary>
    private static void IdleInterval(Action<bool, string> check)
    {
        // 1fps：帧间隔 1000ms。旧写法直接按帧间隔睡，确认龄在 0 与 1000ms 之间来回跳，
        // 越过 400ms 的读帧门槛后任务就“时灵时不灵”。
        var low = FrameConfirm.IdleIntervalMs(1000);
        check(Math.Abs(low - FrameConfirm.IntervalMs) < 1e-9, $"1fps 档轮询上限收到心跳间隔 200ms：实际 {low:F1}ms");

        // 30fps（默认 TargetFps）：帧间隔 33.3ms 比心跳紧，上限就是帧间隔，行为与本批之前完全一致。
        var high = FrameConfirm.IdleIntervalMs(1000.0 / 30);
        check(Math.Abs(high - 1000.0 / 30) < 1e-9, $"30fps 档轮询上限仍是帧间隔：实际 {high:F2}ms");

        // 最坏确认龄 = 两次打点机会之间的间隔（睡一拍 + 打点门槛一拍），必须仍在读帧门槛之内。
        check(FrameConfirm.IdleIntervalMs(1000) * 2 <= FrameConfirm.UsableMs,
            $"最坏确认龄 {low * 2:F0}ms 不超过读帧门槛 {FrameConfirm.UsableMs:F0}ms");
    }

    /// <summary>判据二：开闸认“关闸之后的证据”，确认点算证据，但采集卡死时它不会刷。</summary>
    private static void ResumeEvidence(Action<bool, string> check)
    {
        const double Closed = 2000;

        check(FrameConfirm.ProducedSinceClose(frameAgeMs: 5000, confirmAgeMs: 200, closedForMs: Closed),
            "静止页：只有确认点（帧龄 5s、确认龄 0.2s）也能开闸，不必先动一下画面");
        check(FrameConfirm.ProducedSinceClose(frameAgeMs: 100, confirmAgeMs: 5000, closedForMs: Closed),
            "真帧照旧能开闸（帧龄 0.1s、确认龄 5s）");
        check(!FrameConfirm.ProducedSinceClose(frameAgeMs: 5000, confirmAgeMs: 5000, closedForMs: Closed),
            "采集卡死：帧龄与确认龄都只涨不刷 → 不开闸（1-2 挡住的老风险仍堵着）");
        check(!FrameConfirm.ProducedSinceClose(frameAgeMs: 3000, confirmAgeMs: 3000, closedForMs: Closed),
            "确认点早于关闸（两个 age 都大于已关闸时长）→ 不算证据");
    }

    /// <summary>判据三之一：点了之后一直等不到“点击之后采到的帧”，不能把这一行永远挂着。</summary>
    private static void PickupConfirmTimeout(Action<bool, string> check)
    {
        var set = PickupFixtures.BuildSet();

        using var pool = new FramePool(6);
        var runner = new PickupRunner(set, PickupFixtures.Band, limits: new PickupLimits(MaxClicks: 3, MaxRounds: 20));
        var clicked = runner.Tick(PickupFixtures.Frame(pool, (0, "interact.talk")), _ => { });
        check(clicked.Kind == PickupKind.Clicked && runner.Clicks == 1, $"第一帧点到第 0 行：{clicked.Kind}/{clicked.Reason}");

        // 点击完成之后采到的帧：时间戳还停在点击之前，说明采集没再出过帧。
        var stale = PickupFixtures.FrameAt(pool, Clock.NowTicks() - Clock.MsToTicks(500), (0, "interact.talk"));

        var waiting = runner.Tick(stale, _ => { }, Clock.NowTicks() + Clock.MsToTicks(1000));
        check(waiting.Kind == PickupKind.Idle && waiting.Reason == PickupReasons.WaitingFrame && runner.Clicks == 1,
            $"1s 内没等到新帧仍是等待态，不重复点（{waiting.Kind}/{waiting.Reason}，clicks={runner.Clicks}）");

        var timedOut = runner.Tick(stale, _ => { }, Clock.NowTicks() + Clock.MsToTicks(1600));
        check(timedOut.Kind == PickupKind.Unconfirmed && timedOut.Reason == PickupReasons.ConfirmTimeout
            && runner.Unconfirmed == 1 && runner.Clicks == 1,
            $"超 1.5s 窗口按未确认收工（{timedOut.Kind}/{timedOut.Reason}，clicks={runner.Clicks}，unconfirmed={runner.Unconfirmed}）");

        // 采集恢复、新帧准时到达：照旧走确认，超时口径不能把正常路径也吞掉。
        var healthy = new PickupRunner(set, PickupFixtures.Band, limits: new PickupLimits(MaxClicks: 3, MaxRounds: 20));
        healthy.Tick(PickupFixtures.Frame(pool, (0, "loot.core")), _ => { });
        var after = PickupFixtures.FrameAt(pool, Clock.NowTicks() + Clock.MsToTicks(100));
        var confirmed = healthy.Tick(after, _ => check(false, "确认阶段不该再点"), Clock.NowTicks() + Clock.MsToTicks(100));
        check(confirmed.Kind == PickupKind.Confirmed && confirmed.Reason == PickupReasons.RowGone && healthy.Unconfirmed == 0,
            $"新帧准时到达仍走确认（{confirmed.Kind}/{confirmed.Reason}）");
    }

    /// <summary>判据三之二：补点用尽又页面不变，及时按未确认收工，但不许“页面一变就收工”。</summary>
    private static void DialogConfirmTimeout(Action<bool, string> check)
    {
        var controls = DialogFixtures.Controls();
        var limits = new DialogLimits(); // 默认：RetryMs 3000 / MaxRetries 2 / ConfirmTimeoutMs 12000
        const string Page = "page.a";

        var runner = new DialogRunner(controls, limits, DialogChoice.First);
        var clicks = 0;
        for (var ms = 0; ms <= 6000; ms += 3000) runner.Tick(DialogFixtures.Frame(Page), T(ms), _ => clicks++);
        check(runner.Clicks == 3 && clicks == 3, $"同页首次点击 + 两次补点：clicks={runner.Clicks}，回调 {clicks}");

        var waiting = runner.Tick(DialogFixtures.Frame(Page), T(9000), _ => clicks++);
        check(waiting.Kind == DialogKind.Waited && !runner.Finished,
            $"补点用尽但未到 12s：继续等，不提前收工（{waiting.Kind}/{waiting.Reason}）");

        var changed = runner.Tick(DialogFixtures.Frame("page.b"), T(9500), _ => clicks++);
        check(changed.Kind == DialogKind.Clicked && !runner.Finished,
            $"页面一变就重新计时、照常点下一页（{changed.Kind}/{changed.Reason}）");

        var stuck = new DialogRunner(controls, limits, DialogChoice.First);
        for (var ms = 0; ms <= 6000; ms += 3000) stuck.Tick(DialogFixtures.Frame(Page), T(ms), _ => { });
        var done = stuck.Tick(DialogFixtures.Frame(Page), T(18000), _ => { });
        check(done.Kind == DialogKind.Finished && done.Reason == "unconfirmed" && stuck.FinishReason == "unconfirmed",
            $"同页 12s 毫无变化 → 按未确认收工（{done.Kind}/{done.Reason}）");
    }
}
