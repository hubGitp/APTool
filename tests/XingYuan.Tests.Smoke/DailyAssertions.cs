using XingYuan.Core;
using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

// 1-6 第 44 组断言：登录 / 领奖 / 邮件 / 商城（模块 id daily.claim）。
// 全部用合成帧跑真状态机，台账用内存假实现；需要真台账的三组（当天去重 / 跨天 / 护栏）
// 在 DailyLedgerAssertions 里，因为它们要验的正是「写下去的台账第二遍还认不认」。
internal static class DailyAssertions
{
    internal static void Run(Action<bool, string> check)
    {
        Console.WriteLine("  · 登录段：先点 enter_button，命中 HUD 就停手");
        Login(check);
        Console.WriteLine("  · 领奖全流程：open → page → claim → close");
        RewardFlow(check);
        Console.WriteLine("  · 空列表 / 台账写不下去 / 弹窗优先");
        EmptyList(check);
        UnwritableLedger(check);
        PopupFirst(check);
        Console.WriteLine("  · 当天去重 / 跨天可再领 / 跨重置点护栏（真台账）");
        DailyLedgerAssertions.Run(check);
        Console.WriteLine("  · 台账撕尾 / 参数 / 分区解析 / 缺控件");
        DailyDataAssertions.Run(check);
    }

    /// <summary>内存假台账：只记调用次序与次数，不碰磁盘。领取意图落盘 = MarkIntent 被调用。</summary>
    private sealed class FakeClaimLog : IDailyClaimLog
    {
        private readonly HashSet<string> _claimed = new(StringComparer.Ordinal);

        internal List<string> Intents { get; } = [];

        internal List<string> Dones { get; } = [];

        public bool IsClaimed(string section) => _claimed.Contains(section);

        public void MarkIntent(string section)
        {
            Intents.Add(section);
            // 先写后点：意图一落盘，本进程内也算「领过」（与真台账同口径）。
            _claimed.Add(section);
        }

        public void MarkDone(string section) => Dones.Add(section);
    }

    /// <summary>领奖分区的完整一段：入口 → 页面 → 领取 → 领取按钮消失 → 关页面 → 页面消失 → 收工。</summary>
    internal static List<DailyTick> DriveReward(DailyRunner runner, List<Vec2> clicks)
    {
        var page = DailyControls.PageOf(DailySections.Reward);
        var steps = new (string[] Hits, int Ms)[]
        {
            // 第一个 tick 只做「推进到本分区」（MoveNext），所以入口帧要连给两次：
            // Open 态在页面指纹一出现就直接进领取态，那一帧点不到入口。
            ([DailyControls.OpenOf(DailySections.Reward)], 0),
            ([DailyControls.OpenOf(DailySections.Reward)], 1000),
            ([page], 2000),
            ([page, DailyControls.ClaimOf(DailySections.Reward)], 3000),
            ([page], 4000),
            ([page, DailyControls.CloseControl], 5000),
            ([DailyControls.HudAnchor], 6000),
            ([DailyControls.HudAnchor], 7000),
        };

        var ticks = new List<DailyTick>(steps.Length);
        foreach (var (hits, ms) in steps) ticks.Add(runner.Tick(DailyFixtures.Frame(hits), DailyFixtures.T(ms), clicks.Add));
        return ticks;
    }

    private static void Login(Action<bool, string> check)
    {
        var log = new FakeClaimLog();
        var runner = new DailyRunner(DailyFixtures.Controls(), log, new DailyLimits(), [DailySections.Login]);
        var clicks = new List<Vec2>();
        var enter = DailyFixtures.Frame(DailyControls.LoginEnter);
        var hud = DailyFixtures.Frame(DailyControls.HudAnchor);

        var opened = runner.Tick(enter, DailyFixtures.T(0), clicks.Add);
        check(opened.Kind == DailyKind.Advanced && opened.Reason == "enter:login", $"登录段先进入登录态：{opened.Kind}/{opened.Reason}");

        var click = runner.Tick(enter, DailyFixtures.T(1000), clicks.Add);
        check(click.Kind == DailyKind.Clicked && click.Target == DailyControls.LoginEnter, $"登录页只点 enter_button：{click.Kind}/{click.Target}");
        check(DailyFixtures.Same(click.Point, DailyFixtures.ClickOf(DailyControls.LoginEnter)),
            $"点击坐标取 anchor.click：{click.Point?.X:F1},{click.Point?.Y:F1}");
        check(clicks.Count == 1, $"点击回调收到一次：{clicks.Count}");

        var entered = runner.Tick(hud, DailyFixtures.T(2000), clicks.Add);
        check(entered.Kind == DailyKind.Advanced && entered.Reason == "entered", $"命中 daily.hud 才算进了游戏：{entered.Kind}/{entered.Reason}");
        check(clicks.Count == 1 && runner.Clicks == 1, $"进游戏后不再点第二次：callbacks={clicks.Count} clicks={runner.Clicks}");
        check(log.Dones.Contains(DailySections.Login), "进入游戏后补记 done");

        var done = runner.Tick(hud, DailyFixtures.T(3000), clicks.Add);
        check(done.Kind == DailyKind.Finished && done.Reason == "done", $"单分区跑完即收工：{done.Kind}/{done.Reason}");
    }

    private static void RewardFlow(Action<bool, string> check)
    {
        var log = new FakeClaimLog();
        var runner = new DailyRunner(DailyFixtures.Controls(), log, new DailyLimits(), [DailySections.Reward]);
        var clicks = new List<Vec2>();
        var ticks = DriveReward(runner, clicks);

        var open = DailyControls.OpenOf(DailySections.Reward);
        var claim = DailyControls.ClaimOf(DailySections.Reward);

        check(ticks[1].Kind == DailyKind.Clicked && ticks[1].Target == open, $"第 1 步点入口：{ticks[1].Kind}/{ticks[1].Target}");
        check(ticks[2].Kind == DailyKind.Advanced && ticks[2].Reason == "page-open", $"看到页面就进领取态：{ticks[2].Reason}");
        check(ticks[3].Kind == DailyKind.Clicked && ticks[3].Target == claim, $"第 2 步点领取：{ticks[3].Kind}/{ticks[3].Target}");
        check(ticks[4].Kind == DailyKind.Advanced && ticks[4].Reason == "claimed:reward", $"领取按钮消失即确认：{ticks[4].Reason}");
        check(ticks[5].Kind == DailyKind.Clicked && ticks[5].Target == DailyControls.CloseControl, $"第 3 步关页面：{ticks[5].Target}");
        check(ticks[6].Kind == DailyKind.Advanced && ticks[6].Reason == "closed:reward", $"页面消失算关好：{ticks[6].Reason}");
        check(ticks[7].Kind == DailyKind.Finished && runner.FinishReason == "done", $"整段收工：{ticks[7].Kind}/{runner.FinishReason}");

        var expected = new[]
        {
            DailyFixtures.ClickOf(open),
            DailyFixtures.ClickOf(claim),
            DailyFixtures.ClickOf(DailyControls.CloseControl),
        };
        check(clicks.Count == expected.Length, $"一次动作一次点击：{clicks.Count}");
        var samePoints = clicks.Count == expected.Length && clicks.Zip(expected).All(pair => DailyFixtures.Same(pair.First, pair.Second));
        check(samePoints, "三次点击的坐标都等于对应锚点的 click（不是矩形中心）");

        check(log.Intents.Count == 1 && log.Intents[0] == DailySections.Reward, $"先落盘意图再点：intents={log.Intents.Count}");
        check(log.Dones.Contains(DailySections.Reward), "确认后补记 done");
        check(runner.Summary.Contains("claimed=1", StringComparison.Ordinal), runner.Summary);
    }

    private static void EmptyList(Action<bool, string> check)
    {
        var log = new FakeClaimLog();
        var runner = new DailyRunner(DailyFixtures.Controls(), log, new DailyLimits(), [DailySections.Mail]);
        var clicks = new List<Vec2>();
        var page = DailyFixtures.Frame(DailyControls.PageOf(DailySections.Mail), DailyControls.EmptyOf(DailySections.Mail));

        runner.Tick(page, DailyFixtures.T(0), clicks.Add);      // 进入分区
        runner.Tick(page, DailyFixtures.T(1000), clicks.Add);   // 页面打开 → 领取态
        var tick = runner.Tick(page, DailyFixtures.T(2000), clicks.Add);

        check(tick.Kind == DailyKind.Advanced && tick.Reason.Contains("empty", StringComparison.Ordinal), $"空列表正常收工：{tick.Kind}/{tick.Reason}");
        check(runner.Empty == 1, $"empty 计数：{runner.Empty}");
        check(clicks.Count == 0, $"空列表一次点击都没有：{clicks.Count}");
        check(log.Intents.Count == 0, $"空列表不落盘意图：{log.Intents.Count}");
    }

    private static void UnwritableLedger(Action<bool, string> check)
    {
        var dir = DailyFixtures.NewTempDir("unwritable");
        try
        {
            // 把一个已存在的目录当台账文件：追加必然失败（Windows 上是 UnauthorizedAccessException）。
            var path = Path.Combine(dir, "ledger-is-a-directory");
            Directory.CreateDirectory(path);
            var now = DateTimeOffset.Now;
            var log = new DailyClaimLog(new DailyLedger(path), DailyClock.DateKey(now, 4), () => now.UtcDateTime.Ticks, guardHours: 20);

            var reason = string.Empty;
            try
            {
                log.MarkIntent(DailySections.Reward);
            }
            catch (DailyDataException ex)
            {
                reason = ex.Reason;
            }

            check(reason.StartsWith("daily-ledger-unwritable", StringComparison.Ordinal), $"写不下去抛具名理由：{reason}");

            var runner = new DailyRunner(DailyFixtures.Controls(), log, new DailyLimits(), [DailySections.Reward]);
            var clicks = new List<Vec2>();
            var frame = DailyFixtures.Frame(DailyControls.PageOf(DailySections.Reward), DailyControls.ClaimOf(DailySections.Reward));

            // 写不进要在进第一个分区时（第一次读台账）就炸：等点完入口再发现，B 段入口点击已经发出去了。
            var earlyReason = string.Empty;
            try
            {
                runner.Tick(frame, DailyFixtures.T(0), clicks.Add);
            }
            catch (DailyDataException ex)
            {
                earlyReason = ex.Reason;
            }

            check(earlyReason.StartsWith("daily-ledger-unwritable", StringComparison.Ordinal), $"进第一个分区就先探写权限：{earlyReason}");
            check(clicks.Count == 0, $"台账写不下去一次都不点：{clicks.Count}");
            check(runner.Clicks == 0 && runner.Claimed == 0, $"状态机一个动作也没做：clicks={runner.Clicks} claimed={runner.Claimed}");
        }
        finally
        {
            DailyFixtures.DropTempDir(dir);
        }
    }

    private static void PopupFirst(Action<bool, string> check)
    {
        // 弹窗与领取按钮同时命中：弹窗优先（不关掉就点不到后面的东西）。
        var log = new FakeClaimLog();
        var runner = new DailyRunner(DailyFixtures.Controls(), log, new DailyLimits(), [DailySections.Reward]);
        var clicks = new List<Vec2>();
        var frame = DailyFixtures.Frame(
            DailyControls.PageOf(DailySections.Reward),
            DailyControls.ClaimOf(DailySections.Reward),
            DailyControls.PopupClose);

        // 弹窗优先与「进入分区」无关：弹窗一出现，连 MoveNext 都要让它先走。
        runner.Tick(frame, DailyFixtures.T(0), clicks.Add);
        runner.Tick(frame, DailyFixtures.T(1000), clicks.Add);
        var tick = runner.Tick(frame, DailyFixtures.T(2000), clicks.Add);

        var claimPoint = DailyFixtures.ClickOf(DailyControls.ClaimOf(DailySections.Reward));
        check(tick.Kind == DailyKind.Clicked && tick.Target == DailyControls.PopupClose, $"弹窗先关：{tick.Kind}/{tick.Target}");
        check(DailyFixtures.Same(tick.Point, DailyFixtures.ClickOf(DailyControls.PopupClose)), "弹窗点击坐标取 anchor.click");
        check(clicks.Count == 3 && clicks.All(point => !DailyFixtures.Same(point, claimPoint)) && log.Intents.Count == 0,
            $"三次都在关弹窗、一次没碰领取：callbacks={clicks.Count} intents={log.Intents.Count}");

        // 连续命中超过 MaxPopups：以 popup-stuck 失败收工，绝不无限点。
        var stuck = new DailyRunner(DailyFixtures.Controls(), new FakeClaimLog(), new DailyLimits(MaxPopups: 2), [DailySections.Reward]);
        var stuckClicks = new List<Vec2>();
        var last = stuck.Tick(frame, DailyFixtures.T(0), stuckClicks.Add);
        // 一旦判 popup-stuck 就该收工；再 Tick 只会返回 Finished，把「失败那一条」淹掉。
        for (var i = 1; i <= 4 && !stuck.Finished; i++) last = stuck.Tick(frame, DailyFixtures.T(i * 1000), stuckClicks.Add);

        check(last.Kind == DailyKind.Failed && last.Reason.StartsWith("popup-stuck", StringComparison.Ordinal), $"卡住的弹窗判失败：{last.Kind}/{last.Reason}");
        check(stuck.Finished && stuck.Popups == 2 && stuckClicks.Count == 2,
            $"不无限点：finished={stuck.Finished} popups={stuck.Popups} callbacks={stuckClicks.Count}");
        check(stuck.FinishReason.StartsWith("popup-stuck", StringComparison.Ordinal), $"收工理由写进 summary：{stuck.Summary}");
    }
}
