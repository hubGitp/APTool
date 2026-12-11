using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

// 1-6 第 44 组（续）：台账自身的健壮性、参数校验、分区解析与「缺控件一律开不了工」。
// 前三条只看数据，不需要造帧；最后一条要锚点集，用 DailyFixtures 的合成锚点。
internal static class DailyDataAssertions
{
    internal static void Run(Action<bool, string> check)
    {
        TornTail(check);
        Limits(check);
        SectionParsing(check);
        MissingControls(check);
    }

    private static void TornTail(Action<bool, string> check)
    {
        var dir = DailyFixtures.NewTempDir("torn");
        try
        {
            var path = Path.Combine(dir, DailyLedger.FileName);
            var ledger = new DailyLedger(path);
            var at = DateTimeOffset.Now.UtcDateTime.Ticks;

            // 一行完整 + 一行半截（崩溃撕断）。
            ledger.Append(new DailyEntry("2025-01-01", DailySections.Reward, DailySections.ClaimItem, DailyPhase.Done, at));
            File.AppendAllText(path, "{\"date\":\"2025-01-02\",\"section\":\"reward\",\"item\":\"cla");

            var torn = ledger.Load();
            check(torn.TailTorn && torn.Problem is null && torn.Entries.Count == 1,
                $"末行半截判撕尾：torn={torn.TailTorn} problem={torn.Problem} entries={torn.Entries.Count}");

            ledger.RepairTornTail();
            var repaired = ledger.Load();
            check(!repaired.TailTorn && repaired.Problem is null && repaired.Entries.Count == 1, "修完只剩完整行");
            check(File.ReadAllLines(path).Length == 1, $"修复后文件只剩 1 行：{File.ReadAllLines(path).Length}");

            ledger.Append(new DailyEntry("2025-01-03", DailySections.Mail, DailySections.ClaimItem, DailyPhase.Intent, at));
            var appended = ledger.Load();
            check(!appended.TailTorn && appended.Entries.Count == 2, $"修完能接着追加：entries={appended.Entries.Count}");

            // 中段坏行是「文件被改坏」，不是撕尾：必须报 Problem，让调用方 fail-closed。
            var broken = Path.Combine(dir, "broken.jsonl");
            string[] brokenLines =
            [
                "这不是 JSON",
                "{\"date\":\"2025-01-04\",\"section\":\"shop\",\"item\":\"claim\",\"phase\":\"done\",\"at\":1}",
            ];
            File.WriteAllLines(broken, brokenLines);
            var mid = new DailyLedger(broken).Load();
            check(mid.Problem is not null && mid.Entries.Count == 0,
                $"中段坏行报 Problem：problem={mid.Problem} entries={mid.Entries.Count}");
            check(!mid.TailTorn, "中段坏行不算撕尾");

            // 中段坏行不只是「字段非空」：DailyClaimLog 要把结论变成具名异常，Runner 一次都不许点。
            var midLog = new DailyClaimLog(new DailyLedger(broken), "2025-01-04", () => at, guardHours: 20);
            var claimReason = string.Empty;
            try
            {
                midLog.IsClaimed(DailySections.Reward);
            }
            catch (DailyDataException ex)
            {
                claimReason = ex.Reason;
            }

            check(claimReason.StartsWith("daily-ledger-unreadable", StringComparison.Ordinal), $"坏台账给具名理由：{claimReason}");

            var midRunner = new DailyRunner(DailyFixtures.Controls(), midLog, new DailyLimits(), [DailySections.Reward]);
            var midClicks = 0;
            var midFailed = false;
            try
            {
                midRunner.Tick(DailyFixtures.Frame(DailyControls.OpenOf(DailySections.Reward)), DailyFixtures.T(0), _ => midClicks++);
            }
            catch (DailyDataException ex)
            {
                midFailed = ex.Reason.StartsWith("daily-ledger-unreadable", StringComparison.Ordinal);
            }

            check(midFailed && midClicks == 0, $"读不动台账就一次都不点：failed={midFailed} clicks={midClicks}");

            // 台账不存在等于「今天什么都没领」，不许当错误。
            var missing = new DailyLedger(Path.Combine(dir, "nope.jsonl")).Load();
            check(!missing.TailTorn && missing.Problem is null && missing.Entries.Count == 0, "台账不存在等于没领过");
        }
        finally
        {
            DailyFixtures.DropTempDir(dir);
        }
    }

    private static void Limits(Action<bool, string> check)
    {
        var badPage = new DailyLimits(PageWaitMs: 100);
        check(!badPage.TryValidate(out var pageError) && pageError == "config-invalid:pageWaitMs",
            $"等待上限过短要拒绝：{pageError}");

        var badReset = new DailyLimits(ResetHour: 99);
        check(!badReset.TryValidate(out var resetError) && resetError == "config-invalid:resetHour",
            $"重置点越界要拒绝：{resetError}");

        check(new DailyLimits().TryValidate(out var ok) && ok is null, "默认参数合法");
    }

    private static void SectionParsing(Action<bool, string> check)
    {
        var accepted = DailySections.TryParse("mail,shop", out var picked, out var error);
        check(accepted && error is null && picked.Count == 2, $"解析两个分区：count={picked.Count} error={error}");
        check(picked.Count == 2 && picked[0] == DailySections.Mail && picked[1] == DailySections.Shop,
            $"顺序按 All 归一（mail 在 shop 前）：{string.Join(',', picked)}");

        var reversed = DailySections.TryParse("shop,mail", out var normalized, out _);
        check(reversed && normalized.Count == 2 && normalized[0] == DailySections.Mail, "写反了也按 mail → shop 执行");

        var rejected = DailySections.TryParse("xxx", out _, out var invalid);
        check(!rejected && invalid == "section-invalid:xxx", $"未知分区带具名理由：{invalid}");

        var blank = DailySections.TryParse("", out var all, out _);
        check(blank && all.Count == DailySections.All.Count && all[0] == DailySections.Login, $"空串=全做：count={all.Count}");

        var missing = DailySections.TryParse(null, out var fallback, out _);
        check(missing && fallback.Count == DailySections.All.Count, "缺省=全做");

        check(DailySections.ItemOf(DailySections.Login) == DailySections.LoginItem
              && DailySections.ItemOf(DailySections.Shop) == DailySections.ClaimItem, "登录段与其余分区的台账项名不同");
    }

    private static void MissingControls(Action<bool, string> check)
    {
        // 只有 HUD 和进入游戏按钮：公共的 daily.popup.close 缺了。
        var partial = DailyFixtures.Build(DailyControls.HudAnchor, DailyControls.LoginEnter);
        var reason = string.Empty;
        try
        {
            DailyControls.From(partial, [DailySections.Login]);
        }
        catch (DailyDataException ex)
        {
            reason = ex.Reason;
        }

        check(reason == "daily-controls-missing:daily.popup.close", $"缺公共控件就报名字：{reason}");

        var withoutClaim = DailyFixtures.AllNames.Where(name => name != DailyControls.ClaimOf(DailySections.Reward)).ToArray();
        var reason2 = string.Empty;
        try
        {
            DailyControls.From(DailyFixtures.Build(withoutClaim), [DailySections.Reward]);
        }
        catch (DailyDataException ex)
        {
            reason2 = ex.Reason;
        }

        check(reason2 == "daily-controls-missing:daily.reward.claim", $"缺分区控件就报名字：{reason2}");

        var full = DailyControls.From(DailyFixtures.Build(), DailySections.All);
        var probe = full.Probe(DailyFixtures.Frame([.. DailyFixtures.AllNames]));
        var absent = DailyControls.Required(DailySections.All).Where(name => probe.Control(name) is not { Hit: true }).ToArray();
        check(absent.Length == 0, $"锚点集齐就能开工：缺 {string.Join(',', absent)}");
    }
}
