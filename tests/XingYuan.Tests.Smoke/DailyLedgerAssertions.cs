using XingYuan.Core;
using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

// 1-6 第 44 组（续）：需要真台账的三条判据——当天去重、跨天可再领、跨重置点护栏。
// 台账只写 %TEMP%/xy-daily/<唯一名>/ 下，跑完整个目录删掉。
internal static class DailyLedgerAssertions
{
    internal static void Run(Action<bool, string> check)
    {
        SameDayDedupe(check);
        CrossDay(check);
        GuardWindow(check);
    }

    private static void SameDayDedupe(Action<bool, string> check)
    {
        var dir = DailyFixtures.NewTempDir("dedupe");
        try
        {
            var ledger = new DailyLedger(Path.Combine(dir, DailyLedger.FileName));
            var now = DateTimeOffset.Now;
            var todayKey = DailyClock.DateKey(now, 4);
            var nowTicks = now.UtcDateTime.Ticks;

            // 第一遍：正常领一次（意图与完成都由真 DailyClaimLog 落到临时台账里）。
            var firstLog = new DailyClaimLog(ledger, todayKey, () => nowTicks, guardHours: 20);
            var firstRunner = new DailyRunner(DailyFixtures.Controls(), firstLog, new DailyLimits(), [DailySections.Reward]);
            var firstClicks = new List<Vec2>();
            DailyAssertions.DriveReward(firstRunner, firstClicks);
            check(firstClicks.Count == 3 && firstRunner.Claimed == 1,
                $"第一遍正常领取：clicks={firstClicks.Count} claimed={firstRunner.Claimed}");

            var written = ledger.Load();
            check(written.Entries.Count == 2 && written.Entries.All(e => e.Date == todayKey && e.Section == DailySections.Reward),
                $"台账记下意图+完成两条：entries={written.Entries.Count} problem={written.Problem}");

            // 第二遍：同一份台账、同一天。
            var secondLog = new DailyClaimLog(ledger, todayKey, () => nowTicks, guardHours: 20);
            check(secondLog.IsClaimed(DailySections.Reward), "同一天同一分区判为已领");
            var secondRunner = new DailyRunner(DailyFixtures.Controls(), secondLog, new DailyLimits(), [DailySections.Reward]);
            var secondClicks = new List<Vec2>();
            var ticks = DailyAssertions.DriveReward(secondRunner, secondClicks);

            check(ticks[0].Reason.Contains("already-claimed", StringComparison.Ordinal),
                $"跳过理由带 already-claimed：{ticks[0].Reason}");
            check(secondRunner.Skipped > 0, $"整块跳过计数：skipped={secondRunner.Skipped}");
            check(secondClicks.Count == 0, $"第二遍一次都不点：callbacks={secondClicks.Count}");
            check(ticks[^1].Kind == DailyKind.Finished && secondRunner.FinishReason == "done", "跳过后仍算跑完 done");
        }
        finally
        {
            DailyFixtures.DropTempDir(dir);
        }
    }

    /// <summary>造一份只有一条历史记录的临时台账，装成一条 DailyClaimLog + DailyRunner。</summary>
    private static (DailyClaimLog Log, DailyRunner Runner, string Dir) AgedLedger(
        string tag, string dateKey, long atTicks, string todayKey, long nowTicks)
    {
        var dir = DailyFixtures.NewTempDir(tag);
        var ledger = new DailyLedger(Path.Combine(dir, DailyLedger.FileName));
        ledger.Append(new DailyEntry(dateKey, DailySections.Reward, DailySections.ClaimItem, DailyPhase.Done, atTicks));
        var log = new DailyClaimLog(ledger, todayKey, () => nowTicks, guardHours: 20);
        var runner = new DailyRunner(DailyFixtures.Controls(), log, new DailyLimits(), [DailySections.Reward]);
        return (log, runner, dir);
    }

    private static void CrossDay(Action<bool, string> check)
    {
        var now = DateTimeOffset.Now;
        var todayKey = DailyClock.DateKey(now, 4);
        var yesterdayKey = DailyClock.DateKey(now.AddDays(-1), 4);
        var nowTicks = now.UtcDateTime.Ticks;

        // 日期是昨天、距now 30 小时：20 小时护栏已经过了，允许再领一次。
        var aged = AgedLedger("cross-day", yesterdayKey, nowTicks - 30 * TimeSpan.TicksPerHour, todayKey, nowTicks);
        try
        {
            check(!aged.Log.IsClaimed(DailySections.Reward), "日期是昨天、30 小时前，不算今天领过");
            var clicks = new List<Vec2>();
            var ticks = DailyAssertions.DriveReward(aged.Runner, clicks);
            check(ticks[3].Kind == DailyKind.Clicked && ticks[3].Target == DailyControls.ClaimOf(DailySections.Reward),
                $"跨天允许再领：{ticks[3].Kind}/{ticks[3].Target}");
            check(clicks.Count == 3 && aged.Runner.Skipped == 0,
                $"跨天这一轮照常走完：clicks={clicks.Count} skipped={aged.Runner.Skipped}");
        }
        finally
        {
            DailyFixtures.DropTempDir(aged.Dir);
        }
    }

    private static void GuardWindow(Action<bool, string> check)
    {
        var now = DateTimeOffset.Now;
        var todayKey = DailyClock.DateKey(now, 4);
        var yesterdayKey = DailyClock.DateKey(now.AddDays(-1), 4);
        var nowTicks = now.UtcDateTime.Ticks;

        // 日期是昨天（跨了重置点），但只过了 2 小时：20 小时护栏仍然按住。
        var aged = AgedLedger("guard", yesterdayKey, nowTicks - 2 * TimeSpan.TicksPerHour, todayKey, nowTicks);
        try
        {
            check(aged.Log.IsClaimed(DailySections.Reward), "昨天但 2 小时前，仍算领过（护栏未过）");
            var clicks = new List<Vec2>();
            var ticks = DailyAssertions.DriveReward(aged.Runner, clicks);
            check(ticks[0].Reason.Contains("already-claimed", StringComparison.Ordinal), $"护栏内跳过：{ticks[0].Reason}");
            check(aged.Runner.Skipped > 0 && clicks.Count == 0,
                $"护栏内一次都不点：skipped={aged.Runner.Skipped} clicks={clicks.Count}");
        }
        finally
        {
            DailyFixtures.DropTempDir(aged.Dir);
        }
    }
}
