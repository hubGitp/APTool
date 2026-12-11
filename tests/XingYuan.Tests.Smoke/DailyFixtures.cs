using XingYuan.Core;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

// 1-6 的合成素材：把 daily.* 控件按名字画在固定矩形里，再由同一帧反推锚点集——
// 与 1-5 的 DialogFixtures 同一条流程（截图 → 采样 → 存锚点），只是控件名换成日常页的。
//
// 图案不是「画得像真机」，而是「同 id 逐像素相同、异 id 互不相关」——模板匹配能被断言的前提。
// 种子按名字做 FNV 哈希而不是按名字长度：daily.reward.open 与 daily.reward.page 长度一样，
// 长度播种会让两套图案完全相同，一块矩形同时命中两个锚点，断言就全废了。
internal static class DailyFixtures
{
    internal const int Width = 1920;

    internal const int Height = 1080;

    internal const int Stride = Width * 3;

    /// <summary>控件阈值（与 DialogFixtures 同口径：只放行同构图案）。</summary>
    internal const double ControlThreshold = 0.82;

    /// <summary>场景级阈值，只作回落值；实际判定走锚点级阈值。</summary>
    internal const double SceneThreshold = 0.72;

    /// <summary>需要「入口 / 页面 / 领取 / 空列表」四件套的分区（登录段不走这套）。</summary>
    internal static readonly string[] ClaimSections = [DailySections.Reward, DailySections.Mail, DailySections.Shop];

    private static readonly string[] Names;

    private static readonly Dictionary<string, RectI> Rects;

    private static readonly Dictionary<string, FrameBuffer> Cache = new(StringComparer.Ordinal);

    static DailyFixtures()
    {
        var names = new List<string>
        {
            DailyControls.HudAnchor,
            DailyControls.PopupClose,
            DailyControls.CloseControl,
            DailyControls.LoginEnter,
        };
        foreach (var section in ClaimSections)
        {
            names.Add(DailyControls.OpenOf(section));
            names.Add(DailyControls.PageOf(section));
            names.Add(DailyControls.ClaimOf(section));
            names.Add(DailyControls.EmptyOf(section));
        }

        Rects = new Dictionary<string, RectI>(StringComparer.Ordinal);
        for (var i = 0; i < names.Count; i++)
        {
            // 320×90（32 与 18 的整数倍）× 5 列 4 行，矩形之间留 50/60 像素空白，采样互不串味。
            Rects[names[i]] = new RectI(60 + i % 5 * 370, 100 + i / 5 * 150, 320, 90);
        }

        Names = [.. names];
    }

    /// <summary>本夹具覆盖的全部控件名（登录段的 enter_button + 公共控件 + 三个分区四件套）。</summary>
    internal static IReadOnlyList<string> AllNames => Names;

    internal static RectI RectOf(string name) =>
        Rects.TryGetValue(name, out var rect) ? rect : throw new ArgumentException($"未知的日常控件：{name}", nameof(name));

    /// <summary>点击点故意不用矩形中心：否则「用 anchor.click」和「用矩形中心」断言不出区别。</summary>
    internal static Vec2 ClickOf(string name)
    {
        var rect = RectOf(name);
        return new Vec2(rect.X + 21, rect.Y + 13);
    }

    internal static FrameMeta Meta()
        => new(0, Clock.NowTicks(), new RectI(0, 0, Width, Height), Width, Height, Stride, PixelFormat.Bgr24);

    /// <summary>
    /// 造一帧：黑底 + 只有 <paramref name="names"/> 这些控件的图案。没点到名字的位置是纯黑，
    /// 梯度标准差为 0，相似度恒为 0——「这一帧上只有这几个控件」就是这么成立的。
    /// </summary>
    internal static FrameBuffer Frame(params string[] names)
    {
        var key = names.Length == 0 ? "(empty)" : string.Join('|', names);
        if (Cache.TryGetValue(key, out var cached)) return cached;

        // 不能向共享池借槽：FramePool 是采集端三缓冲，复用会让「同池取出多帧」互相覆盖。
        // 这里每帧独占一个小池，池由帧自己牵着（与 DialogFixtures 同一条取舍）。
        var scratch = new FramePool(2);
        var buffer = scratch.Rent(Stride * Height) ?? throw new InvalidOperationException("帧池耗尽");
        Array.Clear(buffer.Pixels, 0, Stride * Height);
        foreach (var name in names) Draw(buffer, RectOf(name), name);
        scratch.Publish(buffer, Meta());
        Cache[key] = buffer;
        return buffer;
    }

    /// <summary>在参考矩形里画确定性噪声：按 id 播种，与矩形位置无关。</summary>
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

    /// <summary>FNV-1a 播种：同长度不同名字（reward.open / reward.page）必须拿到不同图案。</summary>
    internal static int Seed(string id)
    {
        var hash = 2166136261u;
        foreach (var ch in id)
        {
            hash ^= ch;
            hash *= 16777619u;
        }

        return (int)(hash % int.MaxValue);
    }

    /// <summary>由合成帧反推锚点集：只放 <paramref name="names"/> 里的控件，缺的就是缺的。</summary>
    internal static SceneAnchorSet Build(params string[]? names)
    {
        var picked = names is { Length: > 0 } ? names : Names;
        var frame = Frame(picked);
        var set = new SceneAnchorSet()
            .SetSource(SceneId.Home, "synthetic-daily-v1")
            .SetSource(SceneId.Login, "synthetic-daily-v1");

        foreach (var name in picked)
        {
            var rect = RectOf(name);
            // 登录页的「进入游戏」属于 1-1 的 Login 场景，其余都是进游戏后的 HUD/页面控件。
            var scene = string.Equals(name, DailyControls.LoginEnter, StringComparison.Ordinal) ? SceneId.Login : SceneId.Home;
            var anchor = new SceneAnchor(name, rect, SceneAnchorSet.SampleGrid(frame, rect), ClickOf(name), ControlThreshold);
            set.Add(scene, anchor, SceneThreshold);
        }

        return set;
    }

    /// <summary>整套锚点 + 全部四个分区。</summary>
    internal static DailyControls Controls() => DailyControls.From(Build(), DailySections.All);

    /// <summary>临时目录只落在 %TEMP%/xy-daily/&lt;唯一名&gt; 下，绝不在工作区里写文件。</summary>
    internal static string NewTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), "xy-daily", tag + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    internal static void DropTempDir(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // 清理失败无所谓：临时目录本来就会被系统清走。
        }
    }

    internal static long T(int ms) => ms * TimeSpan.TicksPerMillisecond;

    internal static bool Same(Vec2? point, Vec2 expected)
        => point is { } actual && Math.Abs(actual.X - expected.X) < 0.5 && Math.Abs(actual.Y - expected.Y) < 0.5;
}
