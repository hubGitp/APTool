using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MapApp;
using XingYuan.App.ViewModels;
using XingYuan.Core.Maps;

namespace XingYuan.App.Views
{
public partial class MapView : UserControl
{
    private MapViewModel? vm;

    public MapView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += (_, _) => Detach();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        Detach();
        vm = DataContext as MapViewModel;
        if (vm == null) return;

        vm.OverlayChanged += OnOverlayChanged;
        vm.PlayerChanged += OnPlayerChanged;
        StaticLayer.Source = vm;
        PlayerLayer.Source = vm;
    }

    private void Detach()
    {
        if (vm == null) return;
        vm.OverlayChanged -= OnOverlayChanged;
        vm.PlayerChanged -= OnPlayerChanged;
        StaticLayer.Source = null;
        PlayerLayer.Source = null;
        vm = null;
    }

    private void OnOverlayChanged() => StaticLayer.InvalidateVisual();

    private void OnPlayerChanged() => PlayerLayer.InvalidateVisual();
}

/// <summary>
/// 静态叠加层：当前地图的全部点位 + 选中路线的折线与序号点。
/// 只在地图/路线变化时重绘（几何与画笔按 <see cref="MapViewModel.OverlayVersion"/> 缓存）。
/// </summary>
public sealed class MapStaticLayer : FrameworkElement
{
    private static readonly Brush[] CategoryBrushes =
    {
        MapBrush.FromHex("#8A6F4E"),
        MapBrush.FromHex("#6F8A5E"),
        MapBrush.FromHex("#5E7FA3"),
        MapBrush.FromHex("#C49A5A"),
        MapBrush.FromHex("#B45A4A"),
    };

    private static readonly Brush PinBrush = MapBrush.FromHex("#483423");
    private static readonly Brush PinTextBrush = MapBrush.FromHex("#F6EDD8");
    private static readonly Pen PinPen = FrozenPen("#FFFDF7", 1.5);
    private static readonly Typeface LabelTypeface = new("Microsoft YaHei UI");

    private MapViewModel? source;
    private int cachedVersion = -1;
    private double cachedWidth;
    private double cachedHeight;
    private List<StreamGeometry>? cachedLines;
    private List<Pen>? cachedPens;

    public MapStaticLayer()
    {
        IsHitTestVisible = false;
    }

    public MapViewModel? Source
    {
        get => source;
        set
        {
            source = value;
            cachedVersion = -1;
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        var vm = source;
        if (w <= 0 || h <= 0 || vm == null) return;

        var markers = vm.Markers;
        double r = Math.Max(1.4, w / 520.0);
        for (int i = 0; i < markers.Length; i++)
        {
            var m = markers[i];
            // categoryId 来自外部地图 JSON；int.MinValue 的 Math.Abs 会溢出，
            // 用无符号取模保证任何编号都只会落到一个合法画笔。
            int brushIndex = (int)((uint)m.CategoryId % (uint)CategoryBrushes.Length);
            var brush = CategoryBrushes[brushIndex];
            dc.DrawEllipse(brush, null, new Point(m.Nx * w, m.Ny * h), r, r);
        }

        EnsureLineCache(vm, w, h);
        if (cachedLines != null && cachedPens != null)
            for (int i = 0; i < cachedLines.Count; i++)
                dc.DrawGeometry(null, cachedPens[i], cachedLines[i]);

        double pinR = Math.Max(6, w / 110.0);
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (var p in vm.RoutePins)
        {
            var center = new Point(p.Nx * w, p.Ny * h);
            dc.DrawEllipse(PinBrush, PinPen, center, pinR, pinR);
            var text = new FormattedText(p.IndexText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                LabelTypeface, pinR * 0.95, PinTextBrush, pixelsPerDip);
            dc.DrawText(text, new Point(center.X - text.Width / 2, center.Y - text.Height / 2));
        }
    }

    private void EnsureLineCache(MapViewModel vm, double w, double h)
    {
        if (cachedLines != null && cachedPens != null && cachedVersion == vm.OverlayVersion
            && cachedWidth == w && cachedHeight == h)
            return;

        cachedVersion = vm.OverlayVersion;
        cachedWidth = w;
        cachedHeight = h;
        var lines = new List<StreamGeometry>();
        var pens = new List<Pen>();
        double thickness = Math.Max(1.5, w / 400.0);

        foreach (var line in vm.RouteLines)
        {
            var pts = line.Points;
            if (pts.Length < 4) continue;

            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(new Point(pts[0] * w, pts[1] * h), false, false);
                for (int i = 2; i < pts.Length; i += 2)
                    ctx.LineTo(new Point(pts[i] * w, pts[i + 1] * h), true, false);
            }
            geo.Freeze();

            var pen = new Pen(MapBrush.FromHex(line.ColorHex), thickness);
            if (line.Dashed) pen.DashStyle = new DashStyle(new double[] { 4, 3 }, 0);
            pen.Freeze();

            lines.Add(geo);
            pens.Add(pen);
        }

        cachedLines = lines;
        cachedPens = pens;
    }

    private static Pen FrozenPen(string hex, double thickness)
    {
        var pen = new Pen(MapBrush.FromHex(hex), thickness);
        pen.Freeze();
        return pen;
    }
}

/// <summary>
/// 玩家图层：只在定位器给出可信位置、且角色就在当前查看的地图上时画箭头。
/// 位置更新时单独重绘，不牵动点位与折线。
/// </summary>
public sealed class MapPlayerLayer : FrameworkElement
{
    private static readonly Brush ArrowBrush = MapBrush.FromHex("#B45A4A");
    private static readonly Brush HaloBrush = MapBrush.FromHex("#66B45A4A");
    private static readonly Pen ArrowPen = FrozenPen("#FFFDF7", 1.5);

    private MapViewModel? source;

    public MapPlayerLayer()
    {
        IsHitTestVisible = false;
    }

    public MapViewModel? Source
    {
        get => source;
        set
        {
            source = value;
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        var vm = source;
        if (w <= 0 || h <= 0 || vm == null || !vm.PlayerOnThisMap) return;

        double x = vm.PlayerNx * w;
        double y = vm.PlayerNy * h;
        double size = Math.Max(9, w / 55.0);

        dc.DrawEllipse(HaloBrush, null, new Point(x, y), size * 1.6, size * 1.6);

        // facing 是度：0 = 正北（画布上方），顺时针增加
        dc.PushTransform(new RotateTransform(vm.PlayerFacing, x, y));
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(x, y - size), true, true);
            ctx.LineTo(new Point(x + size * 0.72, y + size * 0.8), true, false);
            ctx.LineTo(new Point(x, y + size * 0.42), true, false);
            ctx.LineTo(new Point(x - size * 0.72, y + size * 0.8), true, false);
        }
        geo.Freeze();
        dc.DrawGeometry(ArrowBrush, ArrowPen, geo);
        dc.Pop();
    }

    private static Pen FrozenPen(string hex, double thickness)
    {
        var pen = new Pen(MapBrush.FromHex(hex), thickness);
        pen.Freeze();
        return pen;
    }
}
} // namespace XingYuan.App.Views

namespace XingYuan.App.ViewModels
{
/// <summary>
/// <see cref="MapViewModel"/> 的路线列表与叠加层构建部分。
/// 单独成块是为了把地图页的 ViewModel 控制在 500 行以内。
/// </summary>
public sealed partial class MapViewModel
{
    private void RebuildRouteList()
    {
        string filter = routeSearchText.Trim();
        string mapKey = selectedMap?.Key ?? "";
        var previous = selectedRoute?.Route;

        Routes.Clear();
        foreach (var r in allRoutes)
        {
            if (filter.Length > 0 && r.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
            Routes.Add(new RouteItem(r, mapKey));
        }
        OnPropertyChanged(nameof(RouteCountText));

        RouteItem? restore = null;
        if (previous != null)
            foreach (var item in Routes)
                if (ReferenceEquals(item.Route, previous)) { restore = item; break; }

        SelectedRoute = restore ?? (Routes.Count > 0 ? Routes[0] : null);
    }

    private void RebuildOverlay()
    {
        var map = selectedMap;
        var route = selectedRoute?.Route;

        // 点位还没读回来之前不查点位表（否则会在 UI 线程上解析几 MB 的 JSON）
        bool markersReady = map != null && loadedKey == map.Key;

        var lines = new List<ProjectedLine>();
        var pins = new List<RoutePointItem>();

        if (map != null && route != null)
        {
            int size = map.Info.Size;
            foreach (var seg in route.SegsOn(map.Key))
            {
                foreach (var line in seg.Lines)
                {
                    if (line.Length < 2) continue;
                    var xy = new double[line.Length * 2];
                    int n = 0;
                    foreach (var p in line)
                    {
                        if (!MapProjection.TryNormalize(p.X, p.Y, size, out double nx, out double ny)) continue;
                        xy[n++] = nx;
                        xy[n++] = ny;
                    }
                    if (n < 4) continue;
                    if (n != xy.Length) Array.Resize(ref xy, n);
                    string color = string.IsNullOrWhiteSpace(seg.Color) ? route.Color : seg.Color;
                    lines.Add(new ProjectedLine(xy, color, seg.Dashed));
                }
            }

            if (markersReady)
            {
                var seen = new HashSet<int>();
                void Collect(IEnumerable<int> ids)
                {
                    foreach (int id in ids)
                    {
                        if (!seen.Add(id)) continue;
                        if (!repository.TryGetMarker(map.Key, id, out var m)) continue;
                        if (!MapProjection.TryNormalize(m.X, m.Y, size, out double nx, out double ny)) continue;
                        pins.Add(new RoutePointItem
                        {
                            Index = pins.Count + 1,
                            Name = string.IsNullOrWhiteSpace(m.N) ? "未命名点位" : m.N,
                            Tag = CategoryName(m.T),
                            Nx = nx,
                            Ny = ny,
                        });
                    }
                }

                foreach (var seg in route.SegsOn(map.Key))
                    Collect(seg.Order.Length > 0 ? seg.Order : seg.MarkerIds);
                if (pins.Count == 0) Collect(route.MarkersOn(map.Key));
            }
        }

        routeLines = lines.ToArray();
        routePins = pins.ToArray();
        OverlayVersion++;

        RoutePoints.Clear();
        foreach (var p in routePins) RoutePoints.Add(p);

        OnPropertyChanged(nameof(DetailHero));
        OnPropertyChanged(nameof(DetailStat1V));
        OnPropertyChanged(nameof(DetailStat2V));
        OnPropertyChanged(nameof(DetailStat3V));
        OverlayChanged?.Invoke();
    }

    private string CategoryName(int categoryId) =>
        categoryById.TryGetValue(categoryId, out var c) && !string.IsNullOrWhiteSpace(c.Name)
            ? c.Name
            : "点位";

    private string MapNameOf(string key) => repository.FindMap(key)?.Name ?? key;
}

/// <summary>冻结画刷缓存：路线颜色来自数据，不能每次绑定都新建画刷。</summary>
internal static class MapBrush
{
    private static readonly Dictionary<string, Brush> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static Brush FromHex(string? hex, string fallback = "#8A6F4E")
    {
        string key = string.IsNullOrWhiteSpace(hex) ? fallback : hex.Trim();
        lock (Cache)
        {
            if (Cache.TryGetValue(key, out var cached)) return cached;
            Brush created = Create(key) ?? Create(fallback)!;
            Cache[key] = created;
            return created;
        }
    }

    private static Brush? Create(string hex)
    {
        try
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }
        catch { return null; }
    }
}

public sealed class MapTabItem
{
    public MapTabItem(MapInfo info)
    {
        Info = info;
        Key = info.Key;
        Name = info.Name;
    }

    public MapInfo Info { get; }
    public string Key { get; }
    public string Name { get; }
}

public sealed class RouteItem
{
    public RouteItem(MapRoute route, string mapKey)
    {
        Route = route;
        Name = route.Name;
        ColorHex = string.IsNullOrWhiteSpace(route.Color) ? "#8A6F4E" : route.Color;
        Total = route.Count;
        OnMap = route.CountOn(mapKey);
        OnMapRatio = Total > 0 ? (double)OnMap / Total : 0;
        DotBrush = MapBrush.FromHex(ColorHex);
    }

    public MapRoute Route { get; }
    public string Name { get; }
    public string ColorHex { get; }
    public int Total { get; }
    public int OnMap { get; }
    /// <summary>本图点位占整条路线的比例（真实数据，不是执行进度）。</summary>
    public double OnMapRatio { get; }
    public Brush DotBrush { get; }
    public string StatsText => $"本图 {OnMap} 点 · 共 {Total} 点";
}

public sealed class RoutePointItem
{
    public int Index { get; init; }
    public string Name { get; init; } = "";
    public string Tag { get; init; } = "";
    public double Nx { get; init; }
    public double Ny { get; init; }
    public string IndexText => Index.ToString("00");
}

/// <summary>归一化后的点位（0–1）。</summary>
public readonly struct ProjectedMarker
{
    public ProjectedMarker(double nx, double ny, int categoryId)
    {
        Nx = nx;
        Ny = ny;
        CategoryId = categoryId;
    }

    public double Nx { get; }
    public double Ny { get; }
    public int CategoryId { get; }
}

/// <summary>归一化后的折线：Points 为 x0,y0,x1,y1…</summary>
public sealed class ProjectedLine
{
    public ProjectedLine(double[] points, string colorHex, bool dashed)
    {
        Points = points;
        ColorHex = colorHex;
        Dashed = dashed;
    }

    public double[] Points { get; }
    public string ColorHex { get; }
    public bool Dashed { get; }
}
} // namespace XingYuan.App.ViewModels
