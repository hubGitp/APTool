using XingYuan.Core;
using XingYuan.Core.Frames;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

// 1-5 第 20 组断言：剧情跳过的确定性判据。全部用合成帧，不依赖真机，也不依赖网络。
internal static class DialogAssertions
{
    internal static void Run(Action<bool, string> check)
    {
        Controls(check);
        FailClosed(check);
        PageMemory(check);
        Options(check);
        Priority(check);
        Budgets(check);
        Regressions(check);
        DialogDataAssertions.Run(check);
    }

    private static long T(int ms) => ms * TimeSpan.TicksPerMillisecond;

    private static void Controls(Action<bool, string> check)
    {
        using var pool = new FramePool(8);
        var controls = DialogFixtures.Controls();
        var probe = controls.Probe(DialogFixtures.Frame(pool));

        var skip = probe.Control(DialogControls.SkipControl);
        check(skip is { Hit: true } && skip.Value.Score > 0.99, $"ctl.skip 过阈值：{skip?.Score:F3}");
        check(probe.Hit(DialogControls.AutoControl), "ctl.auto 过阈值");
        check(!probe.Hit(DialogControls.CloseControl), "ctl.close 未出现就不算命中");
        check(probe.Options.Count == 0, "无选项行的页不该报出选项");

        var expect = DialogFixtures.ClickOf(DialogControls.SkipControl);
        check(
            skip is { Hit: true } && Math.Abs(skip.Value.Click.X - expect.X) < 0.5 && Math.Abs(skip.Value.Click.Y - expect.Y) < 0.5,
            $"点击点用 anchor.click（参考中心）：实得 {skip?.Click.X:F1},{skip?.Click.Y:F1}");

        // 1280×720：参考坐标必须等比投影，不能直接当像素用（1-6 的窗口化会踩这个）。
        var anchor = new SceneAnchor("probe", DialogFixtures.Skip, new byte[SceneAnchorSet.GridWidth * SceneAnchorSet.GridHeight], expect, 0.82);
        var point = DialogControls.ClickPoint(anchor, DialogFixtures.Meta(1280, 720));
        check(
            Math.Abs(point.X - expect.X * 1280 / 1920.0) < 0.5 && Math.Abs(point.Y - expect.Y * 720 / 1080.0) < 0.5,
            $"1280×720 投影：实得 {point.X:F1},{point.Y:F1}");

        check(probe.PageHash != 0, "页面指纹（page.body 采样哈希）非零");
    }

    private static void FailClosed(Action<bool, string> check)
    {
        using var pool = new FramePool(8);
        var controls = DialogFixtures.Controls();
        var runner = new DialogRunner(controls, new DialogLimits(), DialogChoice.First);
        var clicks = new List<Vec2>();

        // 一条控件都没有：分数≈0 → 一次都不点
        var empty = DialogFixtures.Frame(pool, "page.a", null, []);
        for (var i = 0; i < 10; i++) runner.Tick(empty, T(i * 500), clicks.Add);
        check(clicks.Count == 0, $"无控件空转零点击：{clicks.Count}");

        // 控件位置上是别的图案（异类）：分数远低于阈值，同样不点
        var foreign = DialogFixtures.Frame(pool, "page.b", null, []);
        DialogFixtures.Draw(foreign, DialogFixtures.Skip, "foreign.pattern");
        DialogFixtures.Draw(foreign, DialogFixtures.Auto, "foreign.pattern");
        var probe = controls.Probe(foreign);
        check(!probe.Hit(DialogControls.SkipControl) && !probe.Hit(DialogControls.AutoControl), "异类图案不许过阈值");

        var second = new DialogRunner(controls, new DialogLimits(), DialogChoice.First);
        for (var i = 0; i < 10; i++) second.Tick(foreign, T(i * 500), clicks.Add);
        check(clicks.Count == 0, $"异类图案空转零点击：{clicks.Count}");

        // ZNCC 对整体亮度线性缩放不敏感：压暗 50% 仍然命中——这不是缺陷，写清楚免得后来人误判。
        var dim = DialogFixtures.Frame(pool, "page.c", null, [DialogControls.SkipControl]);
        DialogFixtures.Draw(dim, DialogFixtures.Skip, DialogControls.SkipControl, 0.5);
        check(controls.Probe(dim).Hit(DialogControls.SkipControl), "压暗 50% 仍命中（ZNCC 对线性缩放不敏感）");
    }

    private static void PageMemory(Action<bool, string> check)
    {
        using var pool = new FramePool(8);
        var runner = new DialogRunner(DialogFixtures.Controls(), new DialogLimits(), DialogChoice.First);
        var clicks = new List<Vec2>();
        var pageA = DialogFixtures.Frame(pool, "page.a");
        var pageB = DialogFixtures.Frame(pool, "page.b");

        check(runner.Tick(pageA, T(0), clicks.Add).Kind == DialogKind.Clicked, "首帧命中即点");
        var again = runner.Tick(pageA, T(500), clicks.Add);
        check(again.Kind == DialogKind.Waited && again.Reason == "page-clicked", $"同页第二帧不许再点：{again.Reason}");
        check(runner.Pages == 1 && runner.Clicks == 1, $"计数 clicks={runner.Clicks} pages={runner.Pages}");

        var next = runner.Tick(pageB, T(1000), clicks.Add);
        check(next.Kind == DialogKind.Clicked && next.Target == DialogControls.SkipControl, "换页立刻恢复可点");
        check(runner.Pages == 2 && runner.Clicks == 2, $"换页计数 pages={runner.Pages}");

        // 同页补点：点一下没生效时，隔 3s 再补，最多 2 次
        var retryPoolRunner = new DialogRunner(DialogFixtures.Controls(), new DialogLimits(), DialogChoice.First);
        var retries = new List<Vec2>();
        retryPoolRunner.Tick(pageA, T(0), retries.Add);
        check(retryPoolRunner.Tick(pageA, T(2500), retries.Add).Kind == DialogKind.Waited, "未到 3s 不补点");
        check(retryPoolRunner.Tick(pageA, T(3100), retries.Add).Kind == DialogKind.Clicked, "到 3s 允许补点一次");
        check(retryPoolRunner.Clicks == 2, $"补点后 clicks={retryPoolRunner.Clicks}");
    }

    private static void Options(Action<bool, string> check)
    {
        using var pool = new FramePool(8);
        var controls = DialogFixtures.Controls();
        var rows = DialogFixtures.Frame(pool, "page.a", [0, 1], []);
        var probe = controls.Probe(rows);
        check(probe.Options.Count == 2 && probe.Options[0].RowIndex == 0, $"选项行扫出 {probe.Options.Count} 行");

        // 稳定闸：页面指纹一帧一变（打字机逐字出现）时不许点选项
        var jitter = new DialogRunner(controls, new DialogLimits(), DialogChoice.First);
        var jitterClicks = new List<Vec2>();
        jitter.Tick(DialogFixtures.Frame(pool, "page.a", [0, 1], []), T(0), jitterClicks.Add);
        var unstable = jitter.Tick(DialogFixtures.Frame(pool, "page.b", [0, 1], []), T(500), jitterClicks.Add);
        check(unstable.Kind == DialogKind.Waited && unstable.Reason == "option-unsettled", $"指纹抖动时等：{unstable.Reason}");
        check(jitterClicks.Count == 0, "选项页不稳时零点击");

        // first：连稳 2 帧后点最小行
        var first = new DialogRunner(controls, new DialogLimits(), DialogChoice.First);
        var firstClicks = new List<Vec2>();
        first.Tick(rows, T(0), firstClicks.Add);
        var click = first.Tick(rows, T(500), firstClicks.Add);
        var row0 = new Vec2(DialogFixtures.Band.X + DialogFixtures.Band.Width / 2.0, DialogFixtures.Band.Y + 27);
        check(click.Kind == DialogKind.Clicked && click.Target == "option.row#0", $"first 点第 1 行：{click.Target}");
        check(
            click.Point is { } p0 && Math.Abs(p0.X - row0.X) < 0.5 && Math.Abs(p0.Y - row0.Y) < 0.5,
            $"选项点击点落在行中心：{click.Point?.X:F1},{click.Point?.Y:F1}");
        check(first.Choices == 1, $"choices={first.Choices}");

        // nth:3 点第 3 行；行数不够就退第 1 行并留 option-fallback
        var three = DialogFixtures.Frame(pool, "page.c", [0, 1, 2], []);
        var nth = new DialogRunner(controls, new DialogLimits(), new DialogChoice(true, 3));
        var nthClicks = new List<Vec2>();
        nth.Tick(three, T(0), nthClicks.Add);
        var third = nth.Tick(three, T(500), nthClicks.Add);
        check(third.Target == "option.row#2", $"nth:3 点第 3 行：{third.Target}");

        var fallback = new DialogRunner(controls, new DialogLimits(), new DialogChoice(true, 3));
        var fallbackClicks = new List<Vec2>();
        fallback.Tick(rows, T(0), fallbackClicks.Add);
        var fell = fallback.Tick(rows, T(500), fallbackClicks.Add);
        check(fell.Target == "option.row#0" && fell.Reason == "option-fallback", $"缺行退第 1 行：{fell.Target}/{fell.Reason}");
    }

    private static void Priority(Action<bool, string> check)
    {
        using var pool = new FramePool(8);
        var runner = new DialogRunner(DialogFixtures.Controls(), new DialogLimits(), DialogChoice.First);
        var clicks = new List<Vec2>();
        var both = DialogFixtures.Frame(pool, "page.a", null, [DialogControls.CloseControl, DialogControls.SkipControl]);
        var tick = runner.Tick(both, T(0), clicks.Add);
        check(tick.Target == DialogControls.CloseControl, $"书页优先于跳过：{tick.Target}");
        check(clicks.Count == 1, $"优先级只产生一次点击：{clicks.Count}");
    }

    private static void Budgets(Action<bool, string> check)
    {
        using var pool = new FramePool(8);
        var controls = DialogFixtures.Controls();
        var pageA = DialogFixtures.Frame(pool, "page.a");
        var pageB = DialogFixtures.Frame(pool, "page.b");
        var pageC = DialogFixtures.Frame(pool, "page.c");
        var empty = DialogFixtures.Frame(pool, "page.c", null, []);

        // 冷却：换页也要等够 400ms
        var cool = new DialogRunner(controls, new DialogLimits(), DialogChoice.First);
        var coolClicks = new List<Vec2>();
        var firstTick = cool.Tick(pageA, T(0), coolClicks.Add);
        var coolTick = cool.Tick(pageB, T(100), coolClicks.Add);
        check(coolTick.Reason == "cooldown",
            $"两次点击间隔 <400ms 被压：{coolTick.Kind}/{coolTick.Reason} first={firstTick.Kind}/{firstTick.Reason} " +
            $"h={controls.Probe(pageA).PageHash:X}/{controls.Probe(pageB).PageHash:X}");
        var passedTick = cool.Tick(pageB, T(400), coolClicks.Add);
        check(passedTick.Kind == DialogKind.Clicked, $"过 400ms 才放行：{passedTick.Kind}/{passedTick.Reason} clicks={cool.Clicks}");

        // 预算：maxClicks=2 → 第 3 次点击前收工
        var budget = new DialogRunner(controls, new DialogLimits(MaxClicks: 2), DialogChoice.First);
        var budgetClicks = new List<Vec2>();
        var b1 = budget.Tick(pageA, T(0), budgetClicks.Add);
        var b2 = budget.Tick(pageB, T(500), budgetClicks.Add);
        var over = budget.Tick(pageC, T(1000), budgetClicks.Add);
        check(over.Kind == DialogKind.Finished && over.Reason == "budget",
            $"预算到就收工：{over.Kind}/{over.Reason} b1={b1.Kind}/{b1.Reason} b2={b2.Kind}/{b2.Reason} " +
            $"h={controls.Probe(pageA).PageHash:X}/{controls.Probe(pageB).PageHash:X}/{controls.Probe(pageC).PageHash:X}");
        check(budget.Clicks == 2 && budgetClicks.Count == 2, $"clicks={budget.Clicks} callbacks={budgetClicks.Count}");

        // idle 收工：控件消失 6s
        var idle = new DialogRunner(controls, new DialogLimits(), DialogChoice.First);
        var idleClicks = new List<Vec2>();
        idle.Tick(empty, T(0), idleClicks.Add);
        check(idle.Tick(empty, T(3000), idleClicks.Add).Kind == DialogKind.Waited, "6s 内只等待");
        var finished = idle.Tick(empty, T(6500), idleClicks.Add);
        check(finished.Kind == DialogKind.Finished && finished.Reason == "no-controls", $"空转收工：{finished.Reason}");
        check(idle.Summary.Contains("reason=no-controls", StringComparison.Ordinal), idle.Summary);

        // 超时：maxDurationMs 到就收工（即使控件还在）
        var timed = new DialogRunner(controls, new DialogLimits(MaxDurationMs: 1000), DialogChoice.First);
        var timedClicks = new List<Vec2>();
        timed.Tick(pageA, T(0), timedClicks.Add);
        var expired = timed.Tick(pageA, T(2000), timedClicks.Add);
        check(expired.Kind == DialogKind.Finished && expired.Reason == "timeout", $"超时收工：{expired.Reason}");

        // 代次变化：Reset 后同页可以再点（不清就会把新画面当「点过了」整段跳过）
        var reset = new DialogRunner(controls, new DialogLimits(), DialogChoice.First);
        var resetClicks = new List<Vec2>();
        reset.Tick(pageA, T(0), resetClicks.Add);
        check(reset.Tick(pageA, T(500), resetClicks.Add).Kind == DialogKind.Waited, "Reset 前同页被压");
        reset.Reset();
        check(reset.Tick(pageA, T(1000), resetClicks.Add).Kind == DialogKind.Clicked, "Reset 后同页可再点");
    }
    /// <summary>深审 M1/M2 的回归：卡住页必须能自己收工；Reset 必须连稳定计数一起清。</summary>
    private static void Regressions(Action<bool, string> check)
    {
        var controls = DialogFixtures.Controls();

        // M1：同页补点次数用尽后不能再「永久等待」，必须到时长上限收工 timeout（以前只能等外层取消）。
        var stuck = new DialogRunner(controls, new DialogLimits(MaxDurationMs: 20_000), DialogChoice.First);
        var stuckClicks = new List<Vec2>();
        var stuckPage = DialogFixtures.Frame("page.a", null, [DialogControls.SkipControl]);
        stuck.Tick(stuckPage, T(0), stuckClicks.Add);
        stuck.Tick(stuckPage, T(3000), stuckClicks.Add);
        stuck.Tick(stuckPage, T(6000), stuckClicks.Add);
        var blocked = stuck.Tick(stuckPage, T(6500), stuckClicks.Add);
        check(blocked.Kind == DialogKind.Waited && blocked.Reason == "page-clicked",
            $"补点用尽后先压住：{blocked.Kind}/{blocked.Reason} clicks={stuck.Clicks}");
        var unstuck = stuck.Tick(stuckPage, T(20_500), stuckClicks.Add);
        check(unstuck.Kind == DialogKind.Finished && unstuck.Reason == "timeout",
            $"卡住页自己收工 timeout：{unstuck.Kind}/{unstuck.Reason} clicks={stuck.Clicks}");

        // M2：Reset 漏清稳定计数的话，恢复后首帧就能凑够「连续两帧定型」，选项定型闸被跳过。
        var optionPage = DialogFixtures.Frame("page.a", [0, 1], []);
        var settle = new DialogRunner(controls, new DialogLimits(), DialogChoice.First);
        var settleClicks = new List<Vec2>();
        var s0 = settle.Tick(optionPage, T(0), settleClicks.Add);
        var s1 = settle.Tick(optionPage, T(500), settleClicks.Add);
        check(s0.Reason == "option-unsettled" && s1.Kind == DialogKind.Clicked,
            $"选项页两帧才定型：{s0.Reason} → {s1.Kind}/{s1.Reason}");
        settle.Reset();
        var afterReset = settle.Tick(optionPage, T(1000), settleClicks.Add);
        check(afterReset.Kind == DialogKind.Waited,
            $"Reset 后首帧不许点选项：{afterReset.Kind}/{afterReset.Reason}");
    }
}
