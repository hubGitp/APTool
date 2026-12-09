using XingYuan.Core;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Vision;

// 1-4 的合成素材：20 类交互图标 + 参考条带 + 由帧反推出的模板集。
//
// 图标不是“画得像真机”，而是“每类与其余 19 类互不相关”——这是模板匹配能被断言的前提：
// 同类换行必须 1.00，异类必须远低于阈值。真机模板要等截图后按同一流程补标（见评审遗留 1）。
internal static class PickupFixtures
{
    internal const int Width = 1920;

    internal const int Height = 1080;

    internal const int Stride = Width * 3;

    internal static readonly InteractionBand Band = InteractionBand.Default;

    /// <summary>17 类可交互 + 3 类永不点击（黑名单），共 20 类。</summary>
    internal static readonly string[] Icons =
    {
        "loot.core", "loot.herb", "loot.ore", "loot.fish", "loot.chest", "loot.drop",
        "interact.talk", "interact.climb", "interact.read", "interact.board", "interact.door",
        "interact.teleport", "interact.cook", "interact.craft", "interact.bench", "interact.pet", "interact.seat",
        "guard.shop", "guard.exit", "guard.wallet",
    };

    internal static readonly string[] Blacklisted = { "guard.shop", "guard.exit", "guard.wallet" };

    internal static int Seed(string id) => (Array.IndexOf(Icons, id) + 1) * 7919;

    internal static FrameMeta Meta(int width = Width, int height = Height)
        => new(0, Clock.NowTicks(), new RectI(0, 0, width, height), width, height, width * 3, PixelFormat.Bgr24);

    /// <summary>造一帧：黑底 + 指定行各放一类图标（行号按参考条带算）。</summary>
    internal static FrameBuffer Frame(FramePool pool, params (int Row, string Icon)[] icons)
    {
        var parts = new (RectI Rect, string Icon)[icons.Length];
        for (var i = 0; i < icons.Length; i++) parts[i] = (Band.RowRect(icons[i].Row), icons[i].Icon);
        return FrameRects(pool, parts);
    }

    /// <summary>造一帧：黑底 + 在任意参考矩形上画图标（半遮挡/局部覆盖用）。</summary>
    internal static FrameBuffer FrameRects(FramePool pool, params (RectI Rect, string Icon)[] parts)
    {
        var buffer = pool.Rent(Stride * Height) ?? throw new InvalidOperationException("帧池耗尽");
        Array.Clear(buffer.Pixels, 0, Stride * Height);
        foreach (var (rect, icon) in parts) Draw(buffer, rect, icon);
        pool.Publish(buffer, Meta());
        return buffer;
    }

    /// <summary>同 <see cref="Frame"/>，但指定帧时间戳：确认闸要精确控制“点击前/点击后”的帧。</summary>
    internal static FrameBuffer FrameAt(FramePool pool, long ticks, params (int Row, string Icon)[] icons)
    {
        var parts = new (RectI Rect, string Icon)[icons.Length];
        for (var i = 0; i < icons.Length; i++) parts[i] = (Band.RowRect(icons[i].Row), icons[i].Icon);
        return FrameRectsAt(pool, ticks, parts);
    }

    /// <summary>同 <see cref="FrameRects"/>，但指定帧时间戳。</summary>
    internal static FrameBuffer FrameRectsAt(FramePool pool, long ticks, params (RectI Rect, string Icon)[] parts)
    {
        var buffer = pool.Rent(Stride * Height) ?? throw new InvalidOperationException("帧池耗尽");
        Array.Clear(buffer.Pixels, 0, Stride * Height);
        foreach (var (rect, icon) in parts) Draw(buffer, rect, icon);
        pool.Publish(buffer, Meta() with { TimestampTicks = ticks });
        return buffer;
    }

    /// <summary>在参考矩形内画一类图标：按 (行内相对坐标) 播种，所以同一类换行后逐像素相同。</summary>
    internal static void Draw(FrameBuffer buffer, RectI rect, string icon, double brightness = 1.0)
    {
        var random = new Random(Seed(icon));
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

    /// <summary>造一帧：黑底 + 一行图标按亮度缩放（亮度漂移用；ZNCC 对整体缩放不敏感）。</summary>
    internal static FrameBuffer FrameDim(FramePool pool, int row, string icon, double brightness)
    {
        var buffer = pool.Rent(Stride * Height) ?? throw new InvalidOperationException("帧池耗尽");
        Array.Clear(buffer.Pixels, 0, Stride * Height);
        Draw(buffer, Band.RowRect(row), icon, brightness);
        pool.Publish(buffer, Meta());
        return buffer;
    }

    /// <summary>由合成帧反推 20 类模板——这就是“线下补标”的合成版流程：截图 → 采样 → 存模板。</summary>
    internal static InteractTemplateSet BuildSet()
    {
        using var pool = new FramePool(4);
        var set = new InteractTemplateSet()
            .SetBand(Band)
            .SetSource("synthetic-v1")
            .SetThreshold(InteractTemplateSet.DefaultThreshold);
        foreach (var icon in Icons)
        {
            var frame = Frame(pool, (0, icon));
            set.Add(new InteractTemplate(icon, SceneAnchorSet.SampleGrid(frame, Band.RowRect(0))));
        }

        return set.Disallow(Blacklisted);
    }

    /// <summary>造一帧：一行图标右侧被中性灰面板盖掉一半（弹窗/提示条压住图标的真实形态）。</summary>
    internal static FrameBuffer FrameOccluded(FramePool pool, int row, string icon)
    {
        var buffer = pool.Rent(Stride * Height) ?? throw new InvalidOperationException("帧池耗尽");
        Array.Clear(buffer.Pixels, 0, Stride * Height);
        var rect = Band.RowRect(row);
        Draw(buffer, rect, icon);
        var half = rect.Width / 2;
        for (var y = rect.Y; y < rect.Y + rect.Height; y++)
        {
            var offset = y * Stride + (rect.X + half) * 3;
            for (var x = 0; x < half; x++)
            {
                buffer.Pixels[offset + x * 3] = 128;
                buffer.Pixels[offset + x * 3 + 1] = 128;
                buffer.Pixels[offset + x * 3 + 2] = 128;
            }
        }

        pool.Publish(buffer, Meta());
        return buffer;
    }

    /// <summary>把模板写成 <c>interact.json</c>（<c>--make-interact-templates</c> 与场景共用）。</summary>
    internal static string WriteTemplates(string path)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, BuildSet().ToJson());
        return full;
    }
}
