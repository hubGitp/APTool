using XingYuan.Core;
using XingYuan.Core.Frames;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

// 1-5 第 20 组的第二半：数据契约（anchors.json 能读回来）、Dialog 场景分类、三段剧情串联。
// 与 DialogAssertions 分开是因为一个文件放不下（红线上限 300 行），分界线就是「策略 vs 数据」。
internal static class DialogDataAssertions
{
    internal static void Run(Action<bool, string> check)
    {
        Contract(check);
        RoundTrip(check);
        Classification(check);
        Storyline(check);
    }

    private static long T(int ms) => ms * TimeSpan.TicksPerMillisecond;

    private static void Contract(Action<bool, string> check)
    {
        check(DialogChoice.TryParse("first", out var first) && !first.UseNth, "choice=first");
        check(DialogChoice.TryParse("nth:2", out var nth) && nth.UseNth && nth.Index == 2, "choice=nth:2");
        check(!DialogChoice.TryParse("nth:0", out _) && !DialogChoice.TryParse("nth:x", out _) && !DialogChoice.TryParse("bogus", out _), "非法 choice 一律拒绝");

        check(Throws(() => DialogControls.From(Without(DialogControls.SkipControl)), "dialog-controls-missing:ctl.skip"), "缺 ctl.skip → dialog-controls-missing");
        check(Throws(() => DialogControls.From(WithoutBand()), "dialog-controls-missing:Dialog.band"), "缺 band → dialog-controls-missing");
        check(Throws(() => DialogControls.From(WithBand(new InteractionBand(660, 520, 600, 216, 60))), "band-invalid:row-height:60"), "行高非 18 倍数 → band-invalid");
        check(Throws(() => DialogControls.From(WithBand(new InteractionBand(660, 520, 600, 216, 4))), "band-invalid:"), "行高过小 → band-invalid");
        check(Throws(() => DialogControls.From(new SceneAnchorSet()), "dialog-controls-missing:Dialog"), "无 Dialog 场景 → dialog-controls-missing");

        var limits = new DialogLimits(MaxClicks: 99_999, DelayMs: 1, MaxRetries: 99, IdleFinishMs: 1).Normalized();
        check(
            limits.MaxClicks == DialogLimits.MaxClicksCap && limits.DelayMs == DialogLimits.MinDelayMs
            && limits.MaxRetries == 5 && limits.IdleFinishMs == 500,
            $"参数钳制：{limits.DelayMs}ms/{limits.MaxClicks}/{limits.MaxRetries}/{limits.IdleFinishMs}");
    }

    private static void RoundTrip(Action<bool, string> check)
    {
        var json = DialogFixtures.Build().ToJson();
        var back = SceneAnchorSet.Parse(json);
        var skip = back.AnchorsOf(SceneId.Dialog).First(a => a.Name == DialogControls.SkipControl);
        check(back.BandOf(SceneId.Dialog) == DialogFixtures.Band, $"band 往返：{back.BandOf(SceneId.Dialog)}");
        check(back.SourceOf(SceneId.Dialog) == "synthetic-v1", $"source 往返：{back.SourceOf(SceneId.Dialog)}");
        check(Math.Abs(back.ThresholdFor(SceneId.Dialog, skip) - DialogFixtures.ControlThreshold) < 1e-9, "锚点级阈值往返");
        check(skip.Click is { } click && Math.Abs(click.X - 1765) < 0.01, $"click 往返：{skip.Click?.X:F2}");

        // 真实数据文件：tools/build_anchors.py 生成的 Dialog 场景必须能被读回（防「工具写一套、运行时读丢了」）。
        var path = FindRepoFile("data/scenes/anchors.json");
        check(path is not null, "能找到 data/scenes/anchors.json");
        if (path is null) return;

        var real = SceneAnchorSet.Parse(File.ReadAllText(path));
        var realSkip = real.AnchorsOf(SceneId.Dialog).Select(a => a.Name).ToList();
        check(
            realSkip.Contains(DialogControls.PageAnchor) && realSkip.Contains(DialogControls.CloseControl)
            && realSkip.Contains(DialogControls.OptionAnchor) && realSkip.Contains(DialogControls.AutoControl),
            $"真实 anchors.json 的 Dialog 场景含 4 类控件：{string.Join('|', realSkip)}");
        check(real.BandOf(SceneId.Dialog) is { RowHeight: > 0 } band && band.RowHeight % SceneAnchorSet.GridHeight == 0, "真实锚点的选项条带行高是 18 的倍数");
    }

    private static void Classification(Action<bool, string> check)
    {
        var classifier = new SceneClassifier(DialogFixtures.Build());
        var page = classifier.Classify(DialogFixtures.Frame());
        check(page.Scene == SceneId.Dialog, $"剧情页判 Dialog：{page.Scene}");

        // 页面指纹对不上、又没有控件：不许判成 Dialog（否则任何帧都能当剧情页）
        var stranger = DialogFixtures.Frame("page.z", null, []);
        check(classifier.Classify(stranger).Scene != SceneId.Dialog, "陌生页面不判 Dialog");
    }

    private static void Storyline(Action<bool, string> check)
    {
        var runner = new DialogRunner(DialogFixtures.Controls(), new DialogLimits(), DialogChoice.First);
        var clicks = new List<Vec2>();

        // 第 1 页：选项页（要稳 2 帧）→ 第 2、3 页：普通剧情页 → 之后就没了
        var optionPage = DialogFixtures.Frame("page.a", [0, 1], []);
        runner.Tick(optionPage, T(0), clicks.Add);
        var chosen = runner.Tick(optionPage, T(500), clicks.Add);
        var second = runner.Tick(DialogFixtures.Frame("page.b"), T(1000), clicks.Add);
        var third = runner.Tick(DialogFixtures.Frame("page.c"), T(1500), clicks.Add);
        var end = runner.Tick(DialogFixtures.Frame("page.c", null, []), T(2000), clicks.Add);
        var done = runner.Tick(DialogFixtures.Frame("page.c", null, []), T(9000), clicks.Add);

        check(chosen.Target == "option.row#0", $"3 段剧情里选项命中：{chosen.Target}");
        check(second.Kind == DialogKind.Clicked && third.Kind == DialogKind.Clicked, "每页各点一次");
        check(end.Kind == DialogKind.Waited, $"控件刚消失时只等待：{end.Reason}");
        check(done.Kind == DialogKind.Finished && done.Reason == "no-controls", $"没剧情了就收工：{done.Reason}");
        check(runner.Clicks == 3 && runner.Choices == 1 && runner.Pages == 3, $"clicks={runner.Clicks} choices={runner.Choices} pages={runner.Pages}");
        check(clicks.Count == runner.Clicks, "点击回调次数与计数一致");
    }

    private static SceneAnchorSet Without(string name)
    {
        var full = DialogFixtures.Build();
        var kept = new SceneAnchorSet().SetBand(SceneId.Dialog, DialogFixtures.Band).SetSource(SceneId.Dialog, "synthetic-v1");
        foreach (var anchor in full.AnchorsOf(SceneId.Dialog))
        {
            if (!string.Equals(anchor.Name, name, StringComparison.Ordinal)) kept.Add(SceneId.Dialog, anchor, DialogFixtures.SceneThreshold);
        }

        return kept;
    }

    private static SceneAnchorSet WithoutBand()
    {
        var full = DialogFixtures.Build();
        var kept = new SceneAnchorSet();
        foreach (var anchor in full.AnchorsOf(SceneId.Dialog)) kept.Add(SceneId.Dialog, anchor, DialogFixtures.SceneThreshold);
        return kept;
    }

    private static SceneAnchorSet WithBand(InteractionBand band)
    {
        var full = DialogFixtures.Build();
        var kept = new SceneAnchorSet().SetBand(SceneId.Dialog, band).SetSource(SceneId.Dialog, "synthetic-v1");
        foreach (var anchor in full.AnchorsOf(SceneId.Dialog)) kept.Add(SceneId.Dialog, anchor, DialogFixtures.SceneThreshold);
        return kept;
    }

    private static bool Throws(Func<DialogControls> action, string expected)
    {
        try
        {
            action();
            return false;
        }
        catch (DialogDataException ex)
        {
            return ex.Reason.StartsWith(expected, StringComparison.Ordinal);
        }
    }

    private static string? FindRepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }

        return null;
    }
}
