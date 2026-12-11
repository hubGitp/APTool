using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using XingYuan.Core;
using XingYuan.Core.Logging;
using XingYuan.Core.Overlay;
using XingYuan.Core.Visual;

namespace XingYuan.App.Overlay;

/// <summary>
/// 2-5 屏幕指引覆盖层：无边框透明窗口，画一条路线指引线 + 一个目标角标。
/// 三条硬要求都在这里落地（判定逻辑在 Core，见 <see cref="OverlayWindowStyles"/>）：
/// 1. 鼠标穿透 + 不抢焦点 + 不进任务栏：WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW；
/// 2. 采集隐身：SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)，失败只降级留痕，绝不抛到主程序；
/// 3. 空闲不刷新：没有定时器，只有喂进来的相机/路线变了才重绘一次。
/// </summary>
public partial class GuidanceOverlay : Window
{
    private const int GwlExStyle = -20;

    /// <summary>覆盖层日志目录（与主界面同一个本地数据根，出事时能在一个地方看到）。</summary>
    private static readonly string LogDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XingYuan", "logs");

    private static AgentLog? _log;
    private static bool _themeWarned;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    public GuidanceOverlay()
    {
        InitializeComponent();
    }

    /// <summary>鼠标穿透（点击落到下面的游戏窗口）。必须在 Show 之前设。</summary>
    public bool ClickThrough { get; set; } = true;

    /// <summary>点击不抢焦点。必须在 Show 之前设。</summary>
    public bool NoActivate { get; set; } = true;

    /// <summary>窗口是否真的被排除在采集之外（false 表示降级运行）。</summary>
    public bool CaptureExcluded { get; private set; }

    /// <summary>降级原因（成功时为 null）。取值来自 <see cref="OverlayWindowStyles.ResolveCaptureAffinity"/>。</summary>
    public string? DegradedReason { get; private set; }

    /// <summary>写入窗口的实际扩展样式（诊断用，读的是设完之后的值）。</summary>
    public int AppliedExStyle { get; private set; }

    /// <summary>降级时通知界面：让用户知道“为什么录像里可能有指引线”，而不是自己去猜。</summary>
    public event Action<string>? Warning;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyNativeBehaviour();
    }

    /// <summary>
    /// 加上鼠标穿透/不抢焦点那几个扩展样式，并请求采集隐身。
    /// 全程不抛异常：覆盖层是“锦上添花”的窗口，它出问题不能把主程序带走。
    /// </summary>
    private void ApplyNativeBehaviour()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            RecordDegraded("capture-affinity-no-hwnd");
            return;
        }

        try
        {
            var desired = OverlayWindowStyles.For(ClickThrough, NoActivate);
            var current = GetWindowLong(hwnd, GwlExStyle);
            // 必须用“或”，不能直接赋值：WPF 自己已经设过分层等位，覆盖会把窗口弄成不透明的一整块。
            var merged = OverlayWindowStyles.Merge(current, desired);
            if (merged != current) SetWindowLong(hwnd, GwlExStyle, merged);
            AppliedExStyle = merged;
        }
        catch (Exception ex)
        {
            RecordDegraded($"overlay-exstyle-failed:{ex.GetType().Name}");
            return;
        }

        var succeeded = false;
        var error = 0;
        try
        {
            succeeded = SetWindowDisplayAffinity(hwnd, OverlayWindowStyles.AffinityFor(true));
            if (!succeeded) error = Marshal.GetLastWin32Error();
        }
        catch (Exception ex)
        {
            // DllNotFound / EntryPointNotFound（老系统）也算失败，走同一条降级路径。
            error = ex is EntryPointNotFoundException ? 120 : -1;
        }

        var plan = OverlayWindowStyles.ResolveCaptureAffinity(true, succeeded, error);
        if (plan.Degraded)
        {
            RecordDegraded(plan.Reason);
        }
        else
        {
            CaptureExcluded = plan.Excluded;
            DegradedReason = null;
            LogInfo("覆盖层已请求采集隐身（WDA_EXCLUDEFROMCAPTURE）");
        }
    }

    private void RecordDegraded(string reason)
    {
        CaptureExcluded = false;
        DegradedReason = reason;
        LogWarn($"覆盖层降级：{reason}（指引线照常显示，但可能被录进截图/录像）");
        try
        {
            Warning?.Invoke($"采集隐身不可用（{reason}），指引线可能出现在录像里");
        }
        catch
        {
            // 订阅方自己炸了不该影响覆盖层。
        }
    }

    /// <summary>
    /// 把覆盖层贴到游戏客户区上。参数是设备像素（与 <see cref="GuideShow"/> 里的相机同一套），
    /// 这里按 DPI 换成 WPF 的 DIP，所以 125%/150% 缩放下窗口位置不会偏。
    /// </summary>
    public void Track(RectI clientPixels, double dpiScale)
    {
        var scale = dpiScale > 0.01 ? dpiScale : 1.0;
        Left = clientPixels.X / scale;
        Top = clientPixels.Y / scale;
        Width = Math.Max(1, clientPixels.Width / scale);
        Height = Math.Max(1, clientPixels.Height / scale);
    }

    /// <summary>
    /// 喂一帧指引数据并显示。数据不变就不重绘（没有定时器，也不做空闲重画）。
    /// <paramref name="route"/> 传 null 表示只画目标角标。
    /// </summary>
    public void GuideShow(CameraPose camera, IReadOnlyList<Vec2>? route, Vec2? target)
    {
        if (!IsVisible) Show();
        Surface.Update(camera, route, target);
    }

    /// <summary>清掉画面上的一切（窗口留着，下一次 GuideShow 直接复用，避免反复建窗口）。</summary>
    public void GuideClear() => Surface.Clear();

    /// <summary>可选覆盖色板（原始字节，已过 <see cref="PaletteCatalog"/> 校验）；null 走内置令牌色。</summary>
    public byte[]? Palette
    {
        get => Surface.Palette;
        set
        {
            Surface.Palette = value;
            Surface.InvalidateVisual();
        }
    }

    /// <summary>
    /// 3-5：按服区装载可选色板（<c>&lt;产品根&gt;视觉&lt;服区&gt;palette.bin</c>）。
    /// 缺失 / 被改坏 / 版本不认识都只留一行具名日志并回落内置色——覆盖层不能因为「没打补丁」就不显示。
    /// </summary>
    public void AdoptPalette(string productRoot, string regionId)
    {
        var region = (regionId ?? string.Empty).Trim();
        var load = PaletteCatalog.Load(Path.Combine(productRoot, "视觉", region, "palette.bin"), region);
        if (!load.Ok)
        {
            Palette = null;
            LogInfo($"覆盖层使用内置令牌色（{load.Reason}）");
            return;
        }

        Palette = load.Bytes;
        LogInfo($"覆盖层已装载可选色板 {region}（{load.Sha256[..8]}）");
    }

    /// <summary>不允许最大化：被别的程序 SetWindowPos 撑大就立刻还原。</summary>
    private void OnOverlayStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
    }

    /// <summary>主题缺失只提示一次，避免每帧刷日志。</summary>
    internal static void WarnThemeMissing()
    {
        if (_themeWarned) return;
        _themeWarned = true;
        LogWarn("覆盖层找不到主题资源（Themes/Tokens.xaml），指引线不会绘制");
    }

    private static AgentLog? Sink()
    {
        try
        {
            _log ??= new AgentLog(LogDirectory, "overlay", recentLimit: 400, toConsole: false);
            return _log;
        }
        catch
        {
            // 落盘失败（只读目录/磁盘满）也不能让覆盖层崩：功能仍在跑，只是没留痕。
            return null;
        }
    }

    private static void LogInfo(string message) => Sink()?.Info(message);

    private static void LogWarn(string message) => Sink()?.Warn(message);
}

/// <summary>
/// 覆盖层画布：把 <see cref="ScreenProjection.ProjectPolyline"/> 的结果画成指引线 + 目标角标。
/// 只画两样东西（路线、目标），不做动画/发光/逐帧渐变——覆盖层的开销必须是“改一次画一次”。
/// 颜色全部取自 Themes/Tokens.xaml，这里不写裸色值。
/// </summary>
public sealed class GuidanceSurface : FrameworkElement
{
    private const double LineThickness = 1.9;
    private const double UnderThickness = 3.4;

    private CameraPose _camera;
    private IReadOnlyList<Vec2>? _route;
    private Vec2? _target;
    private IReadOnlyList<ScreenPolyline> _paths = Array.Empty<ScreenPolyline>();
    private ProjectionResult _targetProjection;
    private bool _hasData;

    /// <summary>
    /// 可选覆盖色板（经 <see cref="PaletteCatalog"/> 校验过的原始字节）。null 表示走 Themes/Tokens.xaml 的内置令牌色；
    /// 换色板后必须 <see cref="UIElement.InvalidateVisual"/> 才会重绘（由宿主窗口负责）。
    /// </summary>
    public byte[]? Palette { get; set; }

    /// <summary>喂新数据。相机、路线、目标三者都没变时直接返回——这是“空闲不刷新”的落点。</summary>
    public void Update(CameraPose camera, IReadOnlyList<Vec2>? route, Vec2? target)
    {
        if (_hasData && camera.Equals(_camera) && ReferenceEquals(route, _route) && Nullable.Equals(target, _target)) return;

        _camera = camera;
        _route = route;
        _target = target;
        _paths = route is { Count: > 1 }
            ? ScreenProjection.ProjectPolyline(camera, route)
            : Array.Empty<ScreenPolyline>();
        _targetProjection = target is { } goal ? ScreenProjection.TryProject(camera, goal) : default;
        _hasData = true;
        InvalidateVisual();
    }

    /// <summary>清空画面（不新建窗口、不挂定时器）。</summary>
    public void Clear()
    {
        _hasData = false;
        _route = null;
        _target = null;
        _paths = Array.Empty<ScreenPolyline>();
        _targetProjection = default;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!_hasData || RenderSize.Width < 1 || RenderSize.Height < 1) return;

        var tint = PaletteBrushSource.Build(Palette);
        var accent = tint?.Accent ?? TryFindResource("AccentBrush") as Brush;
        var paper = TryFindResource("OnAccentBrush") as Brush;
        if (accent is null || paper is null)
        {
            GuidanceOverlay.WarnThemeMissing();
            return;
        }

        var gold = tint?.Gold ?? TryFindResource("GoldBrush") as Brush ?? accent;
        var pink = tint?.Pink ?? TryFindResource("PinkBrush") as Brush ?? accent;
        var ink = TryFindResource("InkBrush") as Brush ?? paper;
        var card = Fade(TryFindResource("WhiteOverlayBrush") as Brush, 0.82) ?? paper;
        var slate = Fade(TryFindResource("SlateOverlayBrush") as Brush, 0.72) ?? ink;

        // 投影结果是“参考系 × DPI”的设备像素；元素尺寸是 DIP。两者之比就是绘制用的缩放。
        var scaleX = RenderSize.Width / (_camera.ViewportWidth * _camera.DpiScale);
        var scaleY = RenderSize.Height / (_camera.ViewportHeight * _camera.DpiScale);
        Point ToDip(double x, double y) => new(x * scaleX, y * scaleY);

        // 1. 指引线：先画一层亮底再加主线，亮场景/暗场景都看得见。
        var underPen = new Pen(card, UnderThickness);
        var linePen = new Pen(accent, LineThickness);
        foreach (var path in _paths)
        {
            if (!path.IsDrawable) continue;

            var geometry = new StreamGeometry { FillRule = FillRule.Nonzero };
            using (var context = geometry.Open())
            {
                context.BeginFigure(ToDip(path.Points[0].X, path.Points[0].Y), isFilled: false, isClosed: false);
                for (var i = 1; i < path.Points.Count; i++)
                {
                    context.LineTo(ToDip(path.Points[i].X, path.Points[i].Y), isStroked: true, isSmoothJoin: false);
                }
            }

            geometry.Freeze();
            dc.DrawGeometry(null, underPen, geometry);
            dc.DrawGeometry(null, linePen, geometry);
        }

        // 2. 目标角标：可见画在投影点上，越界贴边，背后在左上角给一句“在背后”。
        if (_target is null) return;

        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var typeface = new Typeface(TryFindResource("UiFont") as FontFamily ?? SystemFonts.MessageFontFamily,
            FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var label = $"{_targetProjection.DistanceMeters:0.0}m";

        if (_targetProjection.Behind)
        {
            DrawHint(dc, paper, slate, pink, typeface, $"目标在背后 · {label}", pixelsPerDip);
            return;
        }

        var maxX = _camera.ViewportWidth * _camera.DpiScale;
        var maxY = _camera.ViewportHeight * _camera.DpiScale;
        var screenX = double.IsNaN(_targetProjection.ScreenX) ? maxX / 2 : _targetProjection.ScreenX;
        var screenY = double.IsNaN(_targetProjection.ScreenY) ? maxY / 2 : _targetProjection.ScreenY;
        // 可见点在视口里；不可见（身前但出界）就贴到最近的一条边当锚点。
        var center = ToDip(
            Math.Clamp(screenX, 14, Math.Max(14, maxX - 14)),
            Math.Clamp(screenY, 14, Math.Max(14, maxY - 14)));
        DrawTargetBadge(dc, center, gold, pink, ink, card, typeface, label, pixelsPerDip);
    }

    /// <summary>菱星角标（令牌里的语汇：菱形 + 细环），不是贴图也没有特效。</summary>
    private static void DrawTargetBadge(DrawingContext dc, Point center, Brush gold, Brush pink, Brush ink, Brush card,
        Typeface typeface, string label, double pixelsPerDip)
    {
        var diamond = new StreamGeometry();
        using (var context = diamond.Open())
        {
            context.BeginFigure(new Point(center.X, center.Y - 9), isFilled: true, isClosed: true);
            context.LineTo(new Point(center.X + 9, center.Y), isStroked: false, isSmoothJoin: false);
            context.LineTo(new Point(center.X, center.Y + 9), isStroked: false, isSmoothJoin: false);
            context.LineTo(new Point(center.X - 9, center.Y), isStroked: false, isSmoothJoin: false);
        }

        diamond.Freeze();
        dc.DrawGeometry(gold, new Pen(pink, 1.4), diamond);

        var text = new FormattedText(label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            typeface, 11.5, ink, pixelsPerDip);
        var origin = new Point(center.X - text.Width / 2, center.Y - 26);
        dc.DrawRectangle(card, null, new Rect(origin.X - 4, origin.Y - 1, text.Width + 8, text.Height + 2));
        dc.DrawText(text, origin);
    }

    /// <summary>“目标在背后”的提示条：贴在左上角，不挡视线也不假装目标就在屏幕上。</summary>
    private static void DrawHint(DrawingContext dc, Brush paper, Brush slate, Brush pink, Typeface typeface,
        string label, double pixelsPerDip)
    {
        var text = new FormattedText(label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            typeface, 12, paper, pixelsPerDip);
        var width = text.Width + 22;
        var height = text.Height + 10;
        var left = 24.0;
        var top = 24.0;
        dc.DrawRoundedRectangle(slate, new Pen(pink, 1.2), new Rect(left, top, width, height), 9, 9);
        dc.DrawText(text, new Point(left + 11, top + 5));
    }

    /// <summary>
    /// 令牌色只调透明度、不改色值：覆盖层压在游戏画面上，必须半透明才不挡视野，
    /// 但颜色仍然只有一个来源（Themes/Tokens.xaml）。
    /// </summary>
    private static Brush? Fade(Brush? brush, double opacity)
    {
        if (brush is not SolidColorBrush solid) return brush;

        var faded = new SolidColorBrush(solid.Color) { Opacity = opacity };
        faded.Freeze();
        return faded;
    }
}
