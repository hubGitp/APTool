using XingYuan.Core;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Vision;

// 1-5 的合成素材：一页「剧情页」= 页面指纹图案 + 若干控件图案 + 若干选项行。
//
// 图案不是「画得像真机」，而是「同 id 逐像素相同、异 id 互不相关」——模板匹配能被断言的前提。
// 真机锚点到位后按同一流程补标（见评审遗留 1）。
internal static class DialogFixtures
{
    internal const int Width = 1920;

    internal const int Height = 1080;

    internal const int Stride = Width * 3;

    // 与 data/scenes/anchors.json 的 Dialog 场景同口径（参考 1920×1080）。
    internal static readonly RectI Page = new(920, 680, 600, 108);

    internal static readonly RectI Skip = new(1690, 880, 150, 56);

    internal static readonly RectI Auto = new(1520, 880, 150, 56);

    internal static readonly RectI Close = new(1700, 120, 90, 90);

    /// <summary>4 行 × 54（18 的整数倍，相位一致）。</summary>
    internal static readonly InteractionBand Band = new(660, 520, 600, 216, 54);

    internal const double SceneThreshold = 0.66;

    internal const double ControlThreshold = 0.82;

    internal static readonly string[] OptionControls = [DialogControls.SkipControl, DialogControls.AutoControl];

    internal static FrameMeta Meta(int width = Width, int height = Height)
        => new(0, Clock.NowTicks(), new RectI(0, 0, width, height), width, height, width * 3, PixelFormat.Bgr24);

    internal static RectI RectOf(string id) => id switch
    {
        DialogControls.SkipControl => Skip,
        DialogControls.AutoControl => Auto,
        DialogControls.CloseControl => Close,
        DialogControls.OptionAnchor => Band.RowRect(0),
        _ => Page,
    };

    internal static Vec2 ClickOf(string id) => id switch
    {
        DialogControls.SkipControl => new Vec2(1765, 908),
        DialogControls.AutoControl => new Vec2(1595, 908),
        DialogControls.CloseControl => new Vec2(1745, 165),
        _ => new Vec2(Page.X + Page.Width / 2.0, Page.Y + Page.Height / 2.0),
    };

    /// <summary>不带帧池的入口：每帧独占一个池（见下面对 FramePool 复用的说明）。</summary>
    internal static FrameBuffer Frame(string page = "page.a", int[]? rows = null, string[]? controls = null)
        => Frame(new FramePool(2), page, rows, controls);

    /// <summary>
    /// 造一帧：黑底 + 页面指纹（<paramref name="page"/> 决定「是第几页」）+ 指定控件 + 指定选项行。
    /// 控件图案的 id 与锚点同名时分数 1.00；换成异类 id 就掉到 ~0（fail-closed 用它验）。
    /// </summary>
    internal static FrameBuffer Frame(FramePool sharedPool, string page = "page.a", int[]? rows = null, string[]? controls = null)
    {
        // 不能向 sharedPool 借槽：FramePool 是采集端三缓冲，第二次 Publish 就会释放首帧的槽位给下一次
        // Rent 复用，于是“同池取出多帧再逐一比对”会互相覆盖（断言里真踩过：page.a/page.b 哈希相同、
        // ctl.skip 只剩一半帧有）。这里每帧独占一个小池，池由帧自己牵着；参数留给调用方表达归属。
        _ = sharedPool;
        var scratch = new FramePool(2);
        var buffer = scratch.Rent(Stride * Height) ?? throw new InvalidOperationException("帧池耗尽");
        Array.Clear(buffer.Pixels, 0, Stride * Height);
        Draw(buffer, Page, page);
        foreach (var control in controls ?? OptionControls) Draw(buffer, RectOf(control), control);
        foreach (var row in rows ?? []) Draw(buffer, Band.RowRect(row), DialogControls.OptionAnchor);
        scratch.Publish(buffer, Meta());
        return buffer;
    }

    /// <summary>在参考矩形里画确定性噪声：按 id 播种，与 rect 无关（换行后逐像素相同）。</summary>
    internal static void Draw(FrameBuffer buffer, RectI rect, string id, double brightness = 1.0)
    {
        var random = new Random(Seed(id));
        for (var y = 0; y < rect.Height; y++)
        {
            var rowOffset = (rect.Y + y) * Stride + rect.X * 3;
            for (var x = 0; x < rect.Width; x++)
            {
                var value = (byte)Math.Clamp(random.Next(0, 256) * brightness, 0, 255);
                var offset = rowOffset + x * 3;
                buffer.Pixels[offset] = value;
                buffer.Pixels[offset + 1] = value;
                buffer.Pixels[offset + 2] = value;
            }
        }
    }

    internal static int Seed(string id) => id switch
    {
        "page.a" => 7919,
        "page.b" => 15838,
        "page.c" => 23757,
        DialogControls.SkipControl => 31676,
        DialogControls.AutoControl => 39595,
        DialogControls.CloseControl => 47514,
        DialogControls.OptionAnchor => 55433,
        _ => 63352 + id.Length,
    };

    /// <summary>由合成帧反推 Dialog 锚点集——和线下补标同一条流程：截图 → 采样 → 存锚点。</summary>
    internal static SceneAnchorSet Build()
    {
        using var pool = new FramePool(4);
        var frame = Frame(pool, "page.a", [0], [DialogControls.SkipControl, DialogControls.AutoControl, DialogControls.CloseControl]);
        var set = new SceneAnchorSet().SetBand(SceneId.Dialog, Band).SetSource(SceneId.Dialog, "synthetic-v1");

        set.Add(SceneId.Dialog, new SceneAnchor(DialogControls.PageAnchor, Page, SceneAnchorSet.SampleGrid(frame, Page), null, SceneThreshold), SceneThreshold);
        foreach (var id in new[] { DialogControls.CloseControl, DialogControls.SkipControl, DialogControls.AutoControl })
        {
            var rect = RectOf(id);
            var anchor = new SceneAnchor(id, rect, SceneAnchorSet.SampleGrid(frame, rect), ClickOf(id), ControlThreshold);
            set.Add(SceneId.Dialog, anchor, SceneThreshold);
        }

        var option = new SceneAnchor(DialogControls.OptionAnchor, Band.RowRect(0), SceneAnchorSet.SampleGrid(frame, Band.RowRect(0)), null, ControlThreshold);
        set.Add(SceneId.Dialog, option, SceneThreshold);
        return set;
    }

    internal static DialogControls Controls() => DialogControls.From(Build());

    /// <summary>把合成锚点写成 <c>anchors.json</c> 形态（IPC 场景用；顺带验证 ToJson/Parse 往返）。</summary>
    internal static string WriteAnchors(string path)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, Build().ToJson());
        return full;
    }
}
