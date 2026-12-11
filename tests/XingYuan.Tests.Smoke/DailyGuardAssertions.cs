using XingYuan.Core;
using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

// 1-6 第 44 组的加固断言（评审 2026-12-12 那轮的 Must/Should Fix）。
// 每一条都钉一个「真机上会误判整轮」的具体路径：暂停吃预算、预算耗尽报错理由错位、
// 参数互相矛盾、台账目录不存在、锚点结构坏掉、只落意图没补 done。
internal static class DailyGuardAssertions
{
    internal static void Run(Action<bool, string> check)
    {
        Console.WriteLine("  · 暂停恢复不烧阶段预算");
        PauseDoesNotBurnStageBudget(check);
        Console.WriteLine("  · 点击预算耗尽的理由：入口/页面 vs 领取");
        OpenBudgetReason(check);
        CloseBudgetIsBenign(check);
        Console.WriteLine("  · 外层步超时与内置闸门的口径");
        TimeoutCoversGates(check);
        PopupBudgetFloor(check);
        Console.WriteLine("  · 锚点结构坏掉 / 台账目录不存在 / 只有 intent 没 done");
        MalformedAnchorsNamedReason(check);
        LedgerDirectoryCreated(check);
        IntentOnlyCountsAsClaimed(check);
    }

    /// <summary>
    /// 内存假台账：与 <c>DailyAssertions.FakeClaimLog</c> 同口径（先写后点、意图即已领）。
    /// 那边是 private 嵌套类，这里单独留一份，避免为了共用而改那个文件的结构。
    /// </summary>
    private sealed class StubLog : IDailyClaimLog
    {
        private readonly HashSet<string> _claimed = new(StringComparer.Ordinal);

        public bool IsClaimed(string section) => _claimed.Contains(section);

        public void MarkIntent(string section) => _claimed.Add(section);

        public void MarkDone(string section)
        {
        }
    }

    /// <summary>
    /// 暂停 30 秒后恢复：状态机时钟必须停在暂停前那一刻。
    /// 不扣停摆时间的话，恢复后的第一帧就「超过 8 秒等页闸门」，整轮判 page-unreachable。
    /// </summary>
    private static void PauseDoesNotBurnStageBudget(Action<bool, string> check)
    {
        var runner = new DailyRunner(DailyFixtures.Controls(), new StubLog(), new DailyLimits(), [DailySections.Reward]);
        var open = DailyFixtures.Frame(DailyControls.OpenOf(DailySections.Reward));
        var page = DailyFixtures.Frame(DailyControls.PageOf(DailySections.Reward));
        var claim = DailyFixtures.Frame(DailyControls.PageOf(DailySections.Reward), DailyControls.ClaimOf(DailySections.Reward));
        var clicks = new List<Vec2>();

        runner.Tick(open, DailyFixtures.T(0), clicks.Add);      // 进入分区
        var clicked = runner.Tick(open, DailyFixtures.T(1000), clicks.Add);
        check(clicked.Kind == DailyKind.Clicked, $"先点入口：{clicked.Kind}/{clicked.Reason}");

        // 用户暂停 30 秒（期间没有 Tick），恢复后墙钟已经走了 30 秒。
        runner.AddIdleMs(30_000);   // 模块走的就是这个毫秒重载，换算写错一个零这里就会红
        var resumed = runner.Tick(page, DailyFixtures.T(31_000), clicks.Add);
        check(resumed.Kind == DailyKind.Advanced && resumed.Reason == "page-open",
            $"暂停恢复后照常进领取态，而不是超时失败：{resumed.Kind}/{resumed.Reason}");

        var claimed = runner.Tick(claim, DailyFixtures.T(32_000), clicks.Add);
        check(claimed.Kind == DailyKind.Clicked, $"恢复后领取照点：{claimed.Kind}/{claimed.Reason}");
        check(!runner.Finished || runner.FinishReason == "done", $"没被暂停误判成失败：{runner.FinishReason}");
    }

    /// <summary>
    /// 页面等不到时用尽入口点击预算：失败理由必须是 page-unreachable，
    /// 不能落到「claim-unconfirmed」——那时候一次领取按钮都没碰过。
    /// </summary>
    private static void OpenBudgetReason(Action<bool, string> check)
    {
        var limits = new DailyLimits(MaxClicksPerSection: 2);
        var runner = new DailyRunner(DailyFixtures.Controls(), new StubLog(), limits, [DailySections.Reward]);
        var open = DailyFixtures.Frame(DailyControls.OpenOf(DailySections.Reward));
        var clicks = new List<Vec2>();

        DailyTick last = runner.Tick(open, DailyFixtures.T(0), clicks.Add);        // 进入分区
        last = runner.Tick(open, DailyFixtures.T(1000), clicks.Add);              // 点入口
        last = runner.Tick(open, DailyFixtures.T(2000), clicks.Add);              // 补点入口（预算用尽）
        for (var i = 3; i <= 16 && !runner.Finished; i++) last = runner.Tick(open, DailyFixtures.T(i * 1000), clicks.Add);

        check(last.Kind == DailyKind.Failed && last.Reason == $"page-unreachable:{DailySections.Reward}",
            $"预算用尽仍看不到页面 = page-unreachable：{last.Kind}/{last.Reason}");
        check(!last.Reason.StartsWith("claim-unconfirmed", StringComparison.Ordinal), $"理由不能说「领取未确认」：{last.Reason}");
        check(clicks.Count == 2, $"预算就是 2 次：callbacks={clicks.Count}");
    }

    /// <summary>
    /// 领完关页面时点击预算已用尽：关不掉是良性（金额已经到账），不能把整轮判失败。
    /// </summary>
    private static void CloseBudgetIsBenign(Action<bool, string> check)
    {
        var limits = new DailyLimits(MaxClicksPerSection: 2);
        var runner = new DailyRunner(DailyFixtures.Controls(), new StubLog(), limits, [DailySections.Reward]);
        var clicks = new List<Vec2>();
        var page = DailyControls.PageOf(DailySections.Reward);
        var steps = new (string[] Hits, int Ms)[]
        {
            ([DailyControls.OpenOf(DailySections.Reward)], 0),
            ([DailyControls.OpenOf(DailySections.Reward)], 1000),
            ([page], 2000),
            ([page, DailyControls.ClaimOf(DailySections.Reward)], 3000),
            ([page], 4000),
            ([page, DailyControls.CloseControl], 5000),
            ([DailyControls.HudAnchor], 6000),
            ([DailyControls.HudAnchor], 7000),
        };

        DailyTick? last = null;
        foreach (var (hits, ms) in steps) last = runner.Tick(DailyFixtures.Frame(hits), DailyFixtures.T(ms), clicks.Add);

        check(last is { Kind: DailyKind.Finished } && runner.FinishReason == "done",
            $"关不掉也要正常收工：{last?.Kind}/{runner.FinishReason}");
        check(runner.Claimed == 1 && clicks.Count == 2, $"领取已发生且只点了 2 次：claimed={runner.Claimed} clicks={clicks.Count}");
    }

    /// <summary>
    /// 登录等待给到 600 秒时，外层步超时不能还是 630 秒级的默认值——
    /// 会以裸 timeout 收场（连 daily.summary 都不写）。下限必须由内置闸门推导。
    /// </summary>
    private static void TimeoutCoversGates(Action<bool, string> check)
    {
        var slow = new DailyLimits(LoginWaitMs: 600_000);
        check(slow.TryValidate(out _), "600s 登录等待本身是合法配置");
        check(slow.MinimumStepTimeoutMs >= 600_000 + 30_000,
            $"步超时下限必须比登录闸门更宽：{slow.MinimumStepTimeoutMs}");

        var defaults = new DailyLimits();
        check(defaults.MinimumStepTimeoutMs < 630_000,
            $"默认参数下 630s 步超时够用（否则默认值就是坏配置）：{defaults.MinimumStepTimeoutMs}");
    }

    /// <summary>
    /// 弹窗预算的下限：0 是「第一个公告就判死整轮」，1 是「点完一次、等盖着的弹窗淡出那两三百毫秒
    /// 就被判 popup-stuck」——都不是能力。最小可用值是「点一次 + 补点一次」。
    /// </summary>
    private static void PopupBudgetFloor(Action<bool, string> check)
    {
        foreach (var value in new[] { 0, 1 })
        {
            var limits = new DailyLimits(MaxPopups: value);
            var ok = limits.TryValidate(out var error);
            check(!ok && error == "config-invalid:maxPopups", $"maxPopups={value} 应被拒绝：ok={ok} err={error}");
        }

        // 最小合法预算（2）也得扛住「点完那次、弹窗还在淡出」的一帧，否则下界改了也是白改。
        var runner = new DailyRunner(DailyFixtures.Controls(), new StubLog(), new DailyLimits(MaxPopups: 2), [DailySections.Reward]);
        var clicks = new List<Vec2>();
        var popup = DailyFixtures.Frame(DailyControls.PopupClose);
        var hud = DailyFixtures.Frame(DailyControls.HudAnchor);
        runner.Tick(popup, DailyFixtures.T(0), clicks.Add);
        runner.Tick(popup, DailyFixtures.T(1000), clicks.Add);
        var last = runner.Tick(hud, DailyFixtures.T(2000), clicks.Add);
        check(last.Kind != DailyKind.Failed, $"淡出残留一帧不该判整轮失败：{last.Kind}/{last.Reason}");
    }

    /// <summary>锚点文件结构对不上（缺 scenes）时给具名理由，不能是裸 NullReferenceException。</summary>
    private static void MalformedAnchorsNamedReason(Action<bool, string> check)
    {
        var dir = DailyFixtures.NewTempDir("anchors-broken");
        try
        {
            var path = Path.Combine(dir, "anchors.json");
            File.WriteAllText(path, "{\"version\":1}");
            Exception? caught = null;
            try
            {
                DailyControls.Load(path, DailySections.All);
            }
            catch (Exception ex)
            {
                caught = ex;
            }

            check(caught is ArgumentException or DailyDataException,
                $"缺 scenes 要给具名理由（ArgumentException/DailyDataException），实际：{caught?.GetType().Name ?? "无异常"}");
        }
        finally
        {
            DailyFixtures.DropTempDir(dir);
        }
    }

    /// <summary>台账目录还不存在时，写权限探测要自己建目录（Append 本来就会建），不能先判「写不下去」。</summary>
    private static void LedgerDirectoryCreated(Action<bool, string> check)
    {
        var dir = DailyFixtures.NewTempDir("ledger-mkdir");
        try
        {
            var now = DateTimeOffset.Now;
            var path = Path.Combine(dir, "nested", "deeper", "claims.jsonl");
            var log = new DailyClaimLog(new DailyLedger(path), DailyClock.DateKey(now, 4), () => now.UtcDateTime.Ticks, 20);

            var reason = string.Empty;
            try
            {
                log.MarkIntent(DailySections.Mail);
            }
            catch (DailyDataException ex)
            {
                reason = ex.Reason;
            }

            check(reason.Length == 0, $"目录不存在不该判写不进去：{reason}");
            check(File.Exists(path), "意图那条记录真的落盘了");
        }
        finally
        {
            DailyFixtures.DropTempDir(dir);
        }
    }

    /// <summary>只落了 intent、没等到 done 就崩了/被停：这条仍必须算「今天已领」，否则就是重复领取。</summary>
    private static void IntentOnlyCountsAsClaimed(Action<bool, string> check)
    {
        var dir = DailyFixtures.NewTempDir("intent-only");
        try
        {
            var now = DateTimeOffset.Now;
            var dateKey = DailyClock.DateKey(now, 4);
            var path = DailyLedger.ResolvePath(dir);

            var first = new DailyClaimLog(new DailyLedger(path), dateKey, () => now.UtcDateTime.Ticks, 20);
            first.MarkIntent(DailySections.Reward);

            var second = new DailyClaimLog(new DailyLedger(path), dateKey, () => now.UtcDateTime.Ticks, 20);
            check(second.IsClaimed(DailySections.Reward), "只有 intent 没有 done 也算今日已领");

            var runner = new DailyRunner(DailyFixtures.Controls(), second, new DailyLimits(), [DailySections.Reward]);
            var clicks = new List<Vec2>();
            var tick = runner.Tick(DailyFixtures.Frame(DailyControls.OpenOf(DailySections.Reward)), DailyFixtures.T(0), clicks.Add);
            check(runner.Skipped == 1 && clicks.Count == 0 && !runner.Finished,
                $"已领的分区整块跳过、一次不点：skipped={runner.Skipped} clicks={clicks.Count} reason={tick.Reason}");
        }
        finally
        {
            DailyFixtures.DropTempDir(dir);
        }
    }
}
