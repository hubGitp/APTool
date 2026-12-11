using System.Diagnostics;
using XingYuan.Core.Hosting;

/// <summary>
/// p3-6 基准：100 轮「失焦 / 切换中 / 失败恢复」组合。
/// <para>
/// 要证明的不是速度，而是一条不变量：**后台观察与切换期间的已知失效档案上，发键次数恒为 0**。
/// 所以每轮都「想发一次键」，再看闸门（<see cref="AccountSessionSnapshot.CanSendInput"/> 与
/// <see cref="CapabilityState.CanSendInput"/> 的与）放行了几次、被谁挡了几次，最后要求三段相加等于轮数。
/// </para>
/// </summary>
internal static class AccountBench
{
    private const int Rounds = 100;

    internal static int Run()
    {
        var root = AccountFixtures.NewRoot();
        try
        {
            AccountPaths.UseProductRoot(root);
            return RunCore();
        }
        finally
        {
            AccountPaths.UseProductRoot(null);
            AccountFixtures.Clean(root);
        }
    }

    private static int RunCore()
    {
        var accounts = new[]
        {
            AccountFixtures.DefaultScope(),
            AccountFixtures.Scope("0123456789abcdef", "eu"),
            AccountFixtures.Scope("fedcba9876543210", "asia"),
        };

        var session = new AccountSession(accounts[0]);
        var sends = 0;
        var blockedBackground = 0;
        var blockedSession = 0;
        var switches = 0;
        var failures = 0;
        var staleProbes = 0;
        var acceptedStale = 0;
        var lastCompleted = 0L;

        var watch = Stopwatch.StartNew();
        for (var round = 0; round < Rounds; round++)
        {
            // 每 3 轮开一次切换：先把会话推进到「等 Stop」，发键采样就落在切换窗口里。
            var switching = 0L;
            if (round % 3 == 0)
            {
                var target = accounts[(round / 3) % (accounts.Length - 1) + 1];
                if (session.TryBeginSwitch(target, out var begun, out _))
                {
                    switching = begun.Generation;
                    switches++;
                }
                else if (session.Current.State != AccountSessionState.Idle)
                {
                    // 上一轮没回到 Idle（不应发生）：强制恢复，避免基准卡在半路。
                    session.Recover();
                }
            }

            // 能力采样：奇数轮前台、偶数轮后台观察。
            var capability = SessionCapability.Evaluate(
                hasWindow: true, isForeground: round % 2 == 1, isMinimized: false, captureRunning: true);

            if (!capability.CanSendInput) blockedBackground++;
            else if (session.CanSendInput) sends++;
            else blockedSession++;

            // 迟到回包：拿已作废的代次试探，一次都不许被采信。
            if (lastCompleted > 0)
            {
                var stale = lastCompleted - 1;
                if (session.IsStale(stale))
                {
                    staleProbes++;
                    if (session.AcceptsReply(stale)) acceptedStale++;
                }
            }

            if (switching == 0) continue;

            // 偶数组走完整链路；奇数组故意让 Stop 超时后恢复。
            if (round % 2 == 0)
            {
                if (session.TryMarkStopped(switching, out _, out _)
                    && session.TryCompleteSwitch(switching, out var done, out _))
                {
                    lastCompleted = done.Generation;
                }
            }
            else
            {
                session.Fail(switching, "account-switch-timeout:stop", out _, out _);
                session.Recover();
                failures++;
            }
        }

        watch.Stop();

        var accountedFor = sends + blockedBackground + blockedSession == Rounds;
        Console.WriteLine(
            $"p3-bench=p3-6 轮数={Rounds} 切换={switches} 失败恢复={failures} " +
            $"发键={sends} 被后台挡={blockedBackground} 被切换挡={blockedSession} " +
            $"旧代次试探={staleProbes} 误采信={acceptedStale} 用时={watch.ElapsedMilliseconds}ms");

        var problems = 0;
        void Assert(bool ok, string name)
        {
            if (ok) return;
            problems++;
            Console.WriteLine($"  FAIL {name}");
        }

        Assert(accountedFor, "每轮都恰好归入 发键/被后台挡/被切换挡 之一");
        Assert(blockedBackground > 0, "基准确实覆盖到后台观察");
        Assert(blockedSession > 0, "基准确实覆盖到切换窗口（会话挡）");
        Assert(sends > 0, "基准确实放行过发键（否则闸门等于永关）");
        Assert(acceptedStale == 0, "旧代次回包一次都没被采信");
        Assert(staleProbes > 0, "旧代次探测确实发生过");
        Assert(switches > 0, "切换链路确实跑过");
        Assert(failures > 0, "失败恢复路径确实跑过");
        Assert(session.CanSendInput, "基准结束时会话回到可发输入状态");

        Console.WriteLine(problems == 0 ? "p3-bench=p3-6 OK" : $"p3-bench=p3-6 失败 {problems} 项");
        return problems == 0 ? 0 : 1;
    }
}
