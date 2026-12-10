using System.Text;
using XingYuan.Core;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Maps;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

/// <summary>
/// 第 35 组（1-7 传送）的合成地图：1920×1080 帧（图标/面板/标题都是确定性噪声块）、从帧派生的锚点与模板、
/// 以及可按帧序列编排、自带虚拟时钟（<see cref="FakeSurface.Wait"/> 不真睡）的假表面。
/// <para>
/// 为什么模板不从 <c>teleport.json</c> 的字节反推帧：<see cref="SceneAnchorSet.SampleInto"/> 算的是格点亮度的一阶差分
/// <c>|Δx|+|Δy|</c>，把模板字节当亮度块涂进帧，采样回来的是模板的**差分**，与模板本身不相关（teleport.json 的模板是 30~229
/// 的独立噪声，邻格平均差 68）。所以反过来：先画帧，再用 <see cref="SceneAnchorSet.SampleGrid"/> 采出灰度写成 teleport.json
/// 形态，走真实的 <see cref="TeleportTemplateSet.TryLoad"/> 加载——命中分数恒为 1.00，验的是扫描与状态机。
/// </para>
/// </summary>
internal static class TeleportFixtures
{
    internal const int Width = 1920;
    internal const int Height = 1080;
    internal const int Stride = Width * 3;

    /// <summary>参考系矩形（1920×1080 口径），名字与 TeleportMapView 的锚点一一对应。</summary>
    internal static readonly RectI TitleRect = new(36, 14, 80, 52);
    internal static readonly RectI CommissionRect = new(36, 80, 80, 52);
    internal static readonly RectI PanelRect = new(700, 400, 200, 120);
    internal static readonly RectI ConfirmRect = new(760, 530, 120, 40);
    internal static readonly RectI CancelRect = new(600, 530, 120, 40);
    internal static readonly RectI BodyRect = new(200, 140, 240, 200);

    internal const int ScanStepX = 24;
    internal const int ScanStepY = 22;

    /// <summary>三个图标窗口：全部落在扫描格点上（x=200+24k、y=140+22k），互不重叠。</summary>
    internal static readonly RectI[] IconWindows = { new(248, 184, 48, 44), new(296, 228, 48, 44), new(344, 206, 48, 44) };

    internal static readonly string[] IconIds = { "tp.tp_001", "tp.tp_002", "tp.tp_003" };
    internal static readonly string[] NodeIds = { "tp_001", "tp_002", "tp_003" };

    /// <summary>合成变换的初值：scale≈0.5 px/m、旋转 0、平移 (500,300)。</summary>
    internal const double PixelsPerMeter = 0.5;
    internal static readonly Vec2 Origin = new(500, 300);

    /// <summary>目标节点落点：稳落在视口（BodyRect 内缩 60px）内；<see cref="PanTargetPixel"/> 才在视口外。</summary>
    internal static readonly RectI TargetWindow = new(248, 228, 48, 44);
    internal static readonly RectI PanTargetWindow = new(248, 272, 48, 44);
    internal static readonly RectI SelectedRect = new(700, 465, 110, 40);
    internal static readonly Vec2 TargetPixel = CenterOf(TargetWindow);

    /// <summary>视口下方 16px 的落点：本体帧里要先拖一次才进视口（增量重标定用例）。</summary>
    internal static readonly Vec2 PanTargetPixel = CenterOf(PanTargetWindow);

    internal static readonly string Root = Path.Combine(AppContext.BaseDirectory, "tmp-teleport");

    private static int _files;

    internal static Vec2 WorldOf(Vec2 pixel) => new((pixel.X - Origin.X) / PixelsPerMeter, (pixel.Y - Origin.Y) / PixelsPerMeter);

    internal static Vec2 CenterOf(RectI window) => new(window.X + window.Width / 2.0, window.Y + window.Height / 2.0);

    /// <summary>一张已发布的合成帧。池子必须活着，租约才能反复取到同一帧（不拷贝像素）。</summary>
    internal sealed class Rendered(FramePool pool, FrameBuffer buffer)
    {
        internal FrameBuffer Buffer { get; } = buffer;

        internal bool TryLease(out FrameLease lease) => pool.TryGetLatest(out lease);
    }

    /// <summary>画一张 1920×1080 帧：先清成黑底，再按 (矩形, 种子) 涂确定性噪声块。</summary>
    internal static Rendered Frame(params (RectI Rect, int Seed)[] patches)
    {
        var pool = new FramePool(2);
        var buffer = pool.Rent(Stride * Height) ?? throw new InvalidOperationException("帧池耗尽");
        Array.Clear(buffer.Pixels, 0, Stride * Height);
        foreach (var (rect, seed) in patches) Paint(buffer, rect, seed);
        pool.Publish(buffer, new FrameMeta(1, Clock.NowTicks(), new RectI(0, 0, Width, Height), Width, Height, Stride, PixelFormat.Bgr24));
        return new Rendered(pool, buffer);
    }

    /// <summary>涂确定性噪声（每像素独立取值）。多涂一列/行：采样会读到矩形的右/下边界格点。</summary>
    private static void Paint(FrameBuffer buffer, RectI rect, int seed)
    {
        var random = new Random(seed);
        for (var y = rect.Y; y <= rect.Bottom && y < Height; y++)
        {
            var row = y * Stride;
            for (var x = rect.X; x <= rect.Right && x < Width; x++)
            {
                var value = (byte)(24 + random.Next(0, 200));
                var offset = row + x * 3;
                buffer.Pixels[offset] = value;
                buffer.Pixels[offset + 1] = value;
                buffer.Pixels[offset + 2] = value;
            }
        }
    }

    /// <summary>标准图标布局；<paramref name="shiftY"/> 让整片图标平移整数个扫描步（模拟拖图之后）。</summary>
    internal static (string Id, RectI Window)[] Icons(int shiftY = 0)
    {
        var items = new (string, RectI)[IconWindows.Length];
        for (var i = 0; i < IconWindows.Length; i++) items[i] = (IconIds[i], IconWindows[i] with { Y = IconWindows[i].Y + shiftY });
        return items;
    }

    /// <summary>地图本体帧：标题 + 三个已解锁图标。</summary>
    internal static Rendered MapBody(int shiftY = 0, bool withTargets = false, bool playerMarker = false)
    {
        var patches = new List<(RectI Rect, int Seed)> { (TitleRect, 11) };
        var icons = Icons(shiftY);
        for (var i = 0; i < icons.Length; i++) patches.Add((icons[i].Window, 21 + i));
        if (withTargets)
        {
            patches.Add((TargetWindow with { Y = TargetWindow.Y + shiftY }, 24));
            patches.Add((PanTargetWindow with { Y = PanTargetWindow.Y + shiftY }, 25));
        }
        if (playerMarker) patches.Add((TargetWindow, 55));
        return Frame(patches.ToArray());
    }

    /// <summary>确认面板帧：标题 + 面板指纹 + 确认/取消按钮。</summary>
    internal static Rendered MapPanel(int target = 7, bool buttonEnabled = true) =>
        Frame((TitleRect, 11), (PanelRect, 31), (ConfirmRect, buttonEnabled ? 32 : 43),
            (CancelRect, 33), (SelectedRect, 40 + target));

    /// <summary>委托（不是地图本体）帧：只贴委托图标。</summary>
    internal static Rendered Commission() => Frame((CommissionRect, 12));

    /// <summary>同一图案贴在两个窗口上（造「两个候选映射到同一节点 id」）。</summary>
    internal static Rendered Duplicated() => Frame((TitleRect, 11), (IconWindows[0], 21), (IconWindows[1], 21));

    /// <summary>空帧（World 场景 / 什么都认不出来）。</summary>
    internal static Rendered World() => Frame();

    /// <summary>把帧上指定窗口采样成模板，写成 teleport.json 形态再走真实的 TryLoad。</summary>
    internal static TeleportTemplateSet Templates(FrameBuffer frame, params (string Id, RectI Window)[] items)
    {
        var entries = new List<string>(items.Length);
        foreach (var (id, window) in items)
        {
            var gray = SceneAnchorSet.SampleGrid(frame, window);
            entries.Add($"{{\"id\":\"{id}\",\"gray\":\"{Convert.ToBase64String(gray)}\"}}");
        }

        var name = $"teleport-{_files++}.json";
        var reason = Load(name, TemplateJson(string.Join(",", entries)));
        if (reason.Length != 0) throw new InvalidOperationException($"模板集加载失败：{reason}");
        return TryLoadByName(name)!;
    }

    /// <summary>最小可用模板集 JSON（坏数据用例自己拼内容）。</summary>
    internal static string TemplateJson(string templates, string? blacklist = null)
        => $"{{\"version\":1,\"grid\":[32,18],\"threshold\":0.82,\"source\":\"synthetic-v1\",\"templates\":[{templates}]"
           + (blacklist is null ? "}" : $",\"blacklist\":[{blacklist}]}}");

    /// <summary>一条模板（灰度是确定性噪声 576 字节）。</summary>
    internal static string TemplateEntry(string id, int seed)
    {
        var random = new Random(seed);
        var gray = new byte[SceneAnchorSet.GridWidth * SceneAnchorSet.GridHeight];
        for (var i = 0; i < gray.Length; i++) gray[i] = (byte)random.Next(0, 256);
        return $"{{\"id\":\"{id}\",\"gray\":\"{Convert.ToBase64String(gray)}\"}}";
    }

    /// <summary>把一段 JSON 写进临时目录并用 TryLoad 加载，返回失败原因（成功时空串）。</summary>
    internal static string Load(string name, string json)
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(Path.Combine(Root, name), json, new UTF8Encoding(false));
        TeleportTemplateSet.TryLoad(Path.Combine(Root, name), out _, out var reason);
        return reason;
    }

    internal static TeleportTemplateSet? TryLoadByName(string name)
        => TeleportTemplateSet.TryLoad(Path.Combine(Root, name), out var set, out _) ? set : null;

    /// <summary>手工拼一张地图场景的锚点表；<paramref name="skip"/> 造「缺一个锚点」的 fail-closed 用例。</summary>
    internal static SceneAnchorSet Anchors(Rendered body, Rendered commission, Rendered panel, string? skip = null)
    {
        var set = new SceneAnchorSet();
        Add(set, TeleportMapView.TitleAnchor, TitleRect, body.Buffer, skip);
        Add(set, TeleportMapView.CommissionAnchor, CommissionRect, commission.Buffer, skip);
        Add(set, TeleportMapView.ConfirmPanelAnchor, PanelRect, panel.Buffer, skip);
        Add(set, TeleportMapView.ConfirmButtonAnchor, ConfirmRect, panel.Buffer, skip);
        Add(set, TeleportMapView.CancelButtonAnchor, CancelRect, panel.Buffer, skip);
        Add(set, TeleportMapView.BodyRegionAnchor, BodyRect, body.Buffer, skip);
        Add(set, "tp.selected.tp_007", SelectedRect, panel.Buffer, skip);
        Add(set, "tp.selected.tp_008", SelectedRect, MapPanel(8).Buffer, skip);
        Add(set, "tp.selected.tp_009", SelectedRect, MapPanel(9).Buffer, skip);
        Add(set, "tp.selected.tp_001", SelectedRect, MapPanel(1).Buffer, skip);
        return set;
    }

    private static void Add(SceneAnchorSet set, string name, RectI rect, FrameBuffer frame, string? skip)
    {
        if (string.Equals(name, skip, StringComparison.Ordinal)) return;
        set.Add(SceneId.Map, new SceneAnchor(name, rect, SceneAnchorSet.SampleGrid(frame, rect)));
    }

    /// <summary>合成地图包：三个图标节点 + 目标 tp_007 + 拖一次才可见的 tp_008 + 远在视口外的 tp_009。</summary>
    internal static IReadOnlyList<MapTeleport> Nodes()
    {
        var list = new List<MapTeleport>();
        for (var i = 0; i < NodeIds.Length; i++)
        {
            var world = WorldOf(CenterOf(IconWindows[i]));
            list.Add(new MapTeleport(NodeIds[i], NodeIds[i], world.X, world.Y));
        }

        list.Add(TeleportOf("tp_007", TargetPixel));
        list.Add(TeleportOf("tp_008", PanTargetPixel));
        list.Add(TeleportOf("tp_009", new Vec2(1400, 900)));
        return list;
    }

    internal static MapTeleport TeleportOf(string id, Vec2 pixel)
    {
        var world = WorldOf(pixel);
        return new MapTeleport(id, id, world.X, world.Y);
    }

    internal static ITeleportNodeSource NodeSource(IReadOnlyList<MapTeleport>? teleports = null) => new FakeNodes(teleports ?? Nodes());

    internal static FakeSurface Surface(Vec2 position, bool positionAvailable = true, double offsetMeters = 0)
        => new(position, positionAvailable, offsetMeters);

    /// <summary>
    /// 假表面：按脚本返回帧序列（最后一条无限重复）、<see cref="Wait"/> 只记虚拟时钟（不真睡），
    /// 所有输入只记账不发出去——于是「点了几次 / 拖了几次」都是可断言的。
    /// </summary>
    internal sealed class FakeSurface(Vec2 position, bool positionAvailable, double offsetMeters) : ITeleportSurface
    {
        private readonly List<(Rendered Frame, SceneId Scene, bool Stable)> _script = new();
        private int _index;
        private SceneId _scene = SceneId.Unknown;
        private int _waitedMs;
        private bool _stable;
        internal List<string> Steps { get; } = new();
        internal List<(double X1, double Y1, double X2, double Y2, int Steps, int DelayMs)> Drags { get; } = new();
        internal List<(double X, double Y)> Clicks { get; } = new();
        internal bool AllowClick { get; set; } = true;
        internal long? PositionTicks { get; set; }
        internal FakeSurface Add(Rendered frame, SceneId scene, bool stable = true)
        {
            _script.Add((frame, scene, stable));
            return this;
        }

        public bool TryGetFrame(out FrameLease lease, out long nowTicks)
        {
            nowTicks = Clock.NowTicks();
            if (_script.Count == 0)
            {
                lease = default;
                return false;
            }

            var entry = _script[Math.Min(_index, _script.Count - 1)];
            if (_index < _script.Count) _index++;
            _scene = entry.Scene;
            _stable = entry.Stable;
            return entry.Frame.TryLease(out lease);
        }

        public SceneId Scene => _scene;
        public bool Stable => _stable;

        public bool ClickFramePixel(FrameMeta expected, double px, double py)
        {
            if (!AllowClick) return false;
            Clicks.Add((px, py));
            return true;
        }

        public bool DragFramePixel(FrameMeta expected, double x1, double y1, double x2, double y2, int steps, int stepDelayMs)
        {
            Drags.Add((x1, y1, x2, y2, steps, stepDelayMs));
            return true;
        }

        public bool KeyPress(int virtualKey)
        {
            Steps.Add($"key:{virtualKey}");
            return true;
        }

        public bool TryPosition(out PositionSnapshot snapshot)
        {
            if (!positionAvailable)
            {
                snapshot = PositionSnapshot.Unknown;
                return false;
            }

            snapshot = new PositionSnapshot(position.X + offsetMeters, position.Y, 0, "world", 0.9, PositionTicks ?? Clock.NowTicks())
            { MapId = TeleportOptions.Default.MapId };
            return true;
        }

        public void Record(string step, string? detail) => Steps.Add(string.IsNullOrEmpty(detail) ? step : $"{step}:{detail}");

        public void Wait(int milliseconds) => _waitedMs += milliseconds;
    }
}
