using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using XingYuan.Core.Maps;
using Path = System.IO.Path;

namespace XingYuan.App.Maps;

/// <summary>
/// 底图画布：只画视口里需要的瓦片，点位按分类聚成一层几何一次画完，滚轮缩放、按住拖动、单击点位。
/// 这里只管「画」和「命中的落点」，所有坐标换算都在 <see cref="MapCanvasMath"/>（纯函数，冒烟单测覆盖）。
/// </summary>
public sealed class MapTileCanvas : FrameworkElement
{
    /// <summary>瓦片缓存上限：一张图 3 级 × 8×8 = 192 片，留点余量就能覆盖完整的一轮缩放任一。</summary>
    private const int TileCacheLimit = 240;

    /// <summary>点位小方块半边长（屏幕像素）。不随缩放变大，放大时才不会糊成一坨。</summary>
    private const double DotRadius = 3.2;

    /// <summary>选中点位的外圈半径。</summary>
    private const double RingRadius = 8;
    /// <summary>画图标时的半径：18 像素见方，和列表里的小图同尺寸。</summary>
    private const double IconRadius = 9;

    /// <summary>屏幕上点位多于这个数就退回画方块：几千张图逐个画会明显拖慢重绘。</summary>
    private const int IconLimit = 300;

    private static readonly string[] CategoryBrushKeys =
    {
        "AccentBrush", "Accent2Brush", "OkBrush", "WaitBrush", "ErrBrush", "DimBrush",
    };

    private readonly Dictionary<string, BitmapSource> _tileCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _tileOrder = new();
    private readonly HashSet<string> _missingTiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MapTileRef> _tileRefs = new();

    private MapDisplayLayer? _layer;
    private string _assetRoot = string.Empty;
    private List<MapDisplayMarker> _visible = new();
    private MapView _view = new(0, 0, 1);
    private string? _selectedId;
    private bool _dragging;
    private bool _dragMoved;
    private Point _dragFrom;
    private MapView _dragView;
    private bool _fitted;
    /// <summary>叠置点位 id（同一处还叠着上下层）：这些点位右上角点一枚小三角。</summary>
    private HashSet<string> _stacked = new(StringComparer.Ordinal);

    /// <summary>追踪圈呼吸一次的时间（毫秒）。</summary>
    private const int PulsePeriodMilliseconds = 1600;

    private readonly DispatcherTimer _pulse;
    private string? _trackId;
    private double? _playerX;
    private double? _playerY;
    private bool _playerFacingReady;
    private double _playerFacing;

    public MapTileCanvas()
    {
        ClipToBounds = true;
        Focusable = false;
        Cursor = Cursors.Arrow;
        _pulse = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _pulse.Tick += OnPulseTick;
    }

    /// <summary>点了某个点位（参数是点位 id）。</summary>
    public event EventHandler<string>? MarkerActivated;

    /// <summary>缩放或平移变了（页面拿它刷新读数）。</summary>
    public event EventHandler? ViewChanged;

    /// <summary>第一次发现瓦片文件缺失（页面拿它提示「先跑一次地图导入」）。</summary>
    public event EventHandler? TilesMissing;

    /// <summary>这张图有没有可用的瓦片规格（没有就只能画点位）。</summary>
    public bool HasBasemap => _layer?.Tiles is { IsValid: true };

    /// <summary>当前缩放倍数，页面显示成百分比。</summary>
    public double Zoom => _view.Zoom;

    public string? SelectedId => _selectedId;

    public IReadOnlyList<MapDisplayMarker> VisibleMarkers => _visible;

    public IReadOnlyList<MapDisplayMarker> Markers => _layer?.Markers ?? (IReadOnlyList<MapDisplayMarker>)Array.Empty<MapDisplayMarker>();

    /// <summary>缺了多少张瓦片（用于诊断，不直接摆到界面上）。</summary>
    public int MissingTileCount => _missingTiles.Count;

    /// <summary>点位图标：icon 名 → 小图。为空表示只画分类方块（没有图标集时的退路）。</summary>
    public Func<string, ImageSource?>? IconLookup { get; set; }

    /// <summary>换图：传 null 表示这张图没有展示层，画布退回「只能看点位」的空态。</summary>
    public void SetLayer(MapDisplayLayer? layer, string assetRoot)
    {
        _layer = layer;
        _assetRoot = assetRoot;
        _tileCache.Clear();
        _tileOrder.Clear();
        _missingTiles.Clear();
        _selectedId = null;
        _fitted = false;
        _visible = layer is null ? new List<MapDisplayMarker>() : layer.Markers.ToList();
        if (layer is not null) Fit();
        else InvalidateVisual();
    }

    /// <summary>按分类与关键词过滤画布上的点（与左栏列表同一套筛选口径）。</summary>
    public void ApplyFilter(int? category, string? keyword)
    {
        _visible = _layer is null
            ? new List<MapDisplayMarker>()
            : _layer.Filter(category, keyword).ToList();
        if (_selectedId is not null && _visible.All(m => !string.Equals(m.Id, _selectedId, StringComparison.Ordinal)))
        {
            _selectedId = null;
        }

        InvalidateVisual();
    }

    /// <summary>
    /// 设置叠置点位集合：传 null 或空集合表示这张图没有同址多层（画布上就不出小三角）。
    /// 只进来一批 id，不关心哪一层在上下 —— 画布不替玩家判断自己在哪层。
    /// </summary>
    public void SetStacks(ISet<string>? stacked)
    {
        _stacked = stacked is null || stacked.Count == 0
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(stacked, StringComparer.Ordinal);
        InvalidateVisual();
    }

    /// <summary>选中一个点位；<paramref name="centerOn"/> 为真时把它挪到画布中间。</summary>
    public void Select(string? id, bool centerOn)
    {
        _selectedId = id;
        if (centerOn && _layer is not null && id is not null && _layer.FindMarker(id) is { } marker)
        {
            _view = MapCanvasMath.CenterOn(_view, marker.X, marker.Y, _layer.Size);
            _fitted = false;
        }

        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>回到全图。</summary>
    public void Fit()
    {
        if (_layer is null) return;
        var width = ActualWidth > 1 ? ActualWidth : 640;
        var height = ActualHeight > 1 ? ActualHeight : 420;
        _view = MapView.Fit(_layer.Size, width, height);
        _fitted = true;
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>以画布中心为准放大或缩小（按钮用）。</summary>
    public void ZoomBy(double factor) =>
        ZoomAt(factor, new Point(Math.Max(ActualWidth, 1) / 2, Math.Max(ActualHeight, 1) / 2));

    private void ZoomAt(double factor, Point anchor)
    {
        if (_layer is null) return;
        _view = MapCanvasMath.ZoomAt(_view, factor, anchor.X, anchor.Y,
            Math.Max(ActualWidth, 1), Math.Max(ActualHeight, 1), _layer.Size);
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    // ===== 画 =====

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0) return;

        dc.DrawRectangle(Coat("CardAltBrush", Brushes.Transparent), null, new Rect(0, 0, width, height));

        if (_layer is null)
        {
            DrawPlateText(dc, UiText.MapNoBasemap, width, height);
            return;
        }

        if (!_fitted) Fit();
        DrawTiles(dc, width, height);
        DrawExtent(dc, width, height);
        DrawMarkers(dc, width, height);
        DrawTrack(dc, width, height);
        DrawPlayer(dc, width, height);
    }

    private void DrawTiles(DrawingContext dc, double width, double height)
    {
        var layer = _layer;
        if (layer?.Tiles is not { IsValid: true }) return;

        _tileRefs.Clear();
        var count = MapCanvasMath.VisibleTiles(_view, layer.Tiles, layer.Size, width, height, _tileRefs);
        if (count == 0) return;

        for (var i = 0; i < count; i++)
        {
            var tile = _tileRefs[i];
            var image = LoadTile(tile);
            if (image is null) continue;
            dc.DrawImage(image, new Rect(tile.ScreenX, tile.ScreenY, tile.ScreenSize, tile.ScreenSize));
        }

        if (_missingTiles.Count > 0 && _missingTiles.Count == count)
        {
            // 整屏一张都读不出来：把说法摆到画布上，别让用户对着空白的深色板猜。
            DrawPlateText(dc, UiText.MapTileMissing, width, height);
        }
    }

    /// <summary>画图幅边界，让人知道图到哪儿为止。</summary>
    private void DrawExtent(DrawingContext dc, double width, double height)
    {
        if (_layer is null) return;
        var topLeft = MapCanvasMath.PixelToScreen(0, 0, _view, width, height);
        var bottomRight = MapCanvasMath.PixelToScreen(_layer.Size, _layer.Size, _view, width, height);
        var rect = new Rect(new Point(topLeft.X, topLeft.Y), new Point(bottomRight.X, bottomRight.Y));
        var brush = Coat("LineBrush", Brushes.Gray);
        dc.DrawRectangle(null, new Pen(brush, 1), rect);
    }

    private void DrawMarkers(DrawingContext dc, double width, double height)
    {
        if (_layer is null || _visible.Count == 0) return;

        var groups = new Dictionary<int, List<MapDisplayMarker>>();
        // 全图视图下 4000 多个点位挤在几百像素里，方块得跟着缩小才不会连成一片；放大后回到常规大小。
        var dot = DotRadiusFor(_view.Zoom);
        var onScreen = 0;
        foreach (var marker in _visible)
        {
            if (!MapCanvasMath.OnScreen(marker.X, marker.Y, _view, width, height, dot + 2)) continue;
            onScreen++;
            if (!groups.TryGetValue(marker.Category, out var list))
            {
                list = new List<MapDisplayMarker>();
                groups[marker.Category] = list;
            }

            list.Add(marker);
        }

        // 缩进来看时屏幕上的点位不多，就改画点位自带的图标；全图视图仍只画方块，免得几千张图拖慢重绘。
        var iconsDrawn = onScreen > 0 && onScreen <= IconLimit
            ? DrawIcons(dc, groups, width, height)
            : null;

        foreach (var (category, markers) in groups)
        {
            var geometry = new StreamGeometry { FillRule = FillRule.Nonzero };
            using (var ctx = geometry.Open())
            {
                foreach (var marker in markers)
                {
                    if (iconsDrawn is not null && iconsDrawn.Contains(marker.Id)) continue;
                    var point = MapCanvasMath.PixelToScreen(marker.X, marker.Y, _view, width, height);
                    ctx.BeginFigure(new Point(point.X - dot, point.Y - dot), true, true);
                    ctx.LineTo(new Point(point.X + dot, point.Y - dot), true, false);
                    ctx.LineTo(new Point(point.X + dot, point.Y + dot), true, false);
                    ctx.LineTo(new Point(point.X - dot, point.Y + dot), true, false);
                }
            }

            geometry.Freeze();
            var brush = Coat(CategoryBrushKeys[Math.Abs(category) % CategoryBrushKeys.Length], Brushes.SteelBlue);
            dc.DrawGeometry(brush, null, geometry);
        }

        // 叠置点位（同址还有上下层）在右上角点一枚小三角：只说「这一处不止一层」，图标模式下也照画，免得被图标盖掉。
        if (_stacked.Count > 0)
        {
            var marks = new StreamGeometry { FillRule = FillRule.Nonzero };
            var anyMark = false;
            using (var ctx = marks.Open())
            {
                foreach (var marker in _visible)
                {
                    if (!_stacked.Contains(marker.Id)) continue;
                    if (!MapCanvasMath.OnScreen(marker.X, marker.Y, _view, width, height, dot + 2)) continue;

                    var point = MapCanvasMath.PixelToScreen(marker.X, marker.Y, _view, width, height);
                    var reach = (iconsDrawn is not null && iconsDrawn.Contains(marker.Id) ? IconRadius : dot) + 1.5;
                    var arm = Math.Max(dot * 0.8, 2.4);
                    var cx = point.X + reach;
                    var cy = point.Y - reach;
                    ctx.BeginFigure(new Point(cx, cy - arm * 1.2), true, true);
                    ctx.LineTo(new Point(cx - arm, cy + arm * 0.7), true, false);
                    ctx.LineTo(new Point(cx + arm, cy + arm * 0.7), true, false);
                    anyMark = true;
                }
            }

            if (anyMark)
            {
                marks.Freeze();
                dc.DrawGeometry(Coat("AccentBrush", Brushes.Orange), null, marks);
            }
        }

        var selected = _visible.FirstOrDefault(m => string.Equals(m.Id, _selectedId, StringComparison.Ordinal));
        if (selected is null) return;

        var anchor = MapCanvasMath.PixelToScreen(selected.X, selected.Y, _view, width, height);
        var accent = Coat("AccentBrush", Brushes.Orange);
        dc.DrawEllipse(null, new Pen(accent, 2), new Point(anchor.X, anchor.Y), RingRadius, RingRadius);
        DrawLabel(dc, string.IsNullOrWhiteSpace(selected.Name) ? selected.Id : selected.Name,
            new Point(anchor.X + RingRadius + 4, anchor.Y - 9), Coat("InkBrush", Brushes.Black));
    }

    /// <summary>把屏幕上的点位画成自带图标，返回画成功的点位 id（调用方据此跳过它们的方块）。</summary>
    private HashSet<string>? DrawIcons(
        DrawingContext dc, Dictionary<int, List<MapDisplayMarker>> groups, double width, double height)
    {
        if (IconLookup is null) return null;

        var drawn = new HashSet<string>(StringComparer.Ordinal);
        foreach (var marker in groups.Values.SelectMany(list => list))
        {
            if (string.IsNullOrEmpty(marker.Icon)) continue;
            if (IconLookup(marker.Icon) is not { } icon) continue;

            var point = MapCanvasMath.PixelToScreen(marker.X, marker.Y, _view, width, height);
            dc.DrawImage(icon,
                new Rect(point.X - IconRadius, point.Y - IconRadius, IconRadius * 2, IconRadius * 2));
            drawn.Add(marker.Id);
        }

        return drawn.Count == 0 ? null : drawn;
    }

    // ===== 追踪与「我在哪」 =====

    /// <summary>追踪目标点位 id；null 表示没在追踪。</summary>
    public string? TrackId => _trackId;

    /// <summary>把玩家位置（已换成底图像素）交进来；传 null 表示没有定位，画布上就不画人。</summary>
    public void SetPlayer(double? pixelX, double? pixelY, bool facingAvailable, double facingDegrees)
    {
        _playerX = pixelX;
        _playerY = pixelY;
        _playerFacingReady = facingAvailable;
        _playerFacing = facingDegrees;
        InvalidateVisual();
    }

    /// <summary>
    /// 追踪某个点位：目标在视野里套一圈会呼吸的圈，被拖出视野时贴到视口边上画箭头。
    /// 传 null 取消追踪（顺手把脉冲定时器停掉，别让空闲的地图页一直重绘）。
    /// </summary>
    public void SetTrack(string? markerId)
    {
        var next = string.IsNullOrEmpty(markerId) ? null : markerId;
        var changed = !string.Equals(_trackId, next, StringComparison.Ordinal);
        _trackId = next;
        if (changed)
        {
            if (_trackId is null) _pulse.Stop();
            else if (!_pulse.IsEnabled) _pulse.Start();
        }

        InvalidateVisual();
    }

    private void OnPulseTick(object? sender, EventArgs e) => InvalidateVisual();

    private void DrawTrack(DrawingContext dc, double width, double height)
    {
        if (_trackId is null || _layer is null) return;
        var marker = _layer.Markers.FirstOrDefault(m => string.Equals(m.Id, _trackId, StringComparison.Ordinal));
        if (marker is null) return;

        var accent = Coat("AccentBrush", Brushes.Orange);
        var point = MapCanvasMath.PixelToScreen(marker.X, marker.Y, _view, width, height);
        if (MapCanvasMath.OnScreen(marker.X, marker.Y, _view, width, height, 0))
        {
            // 呼吸圈：相位 0→1，圈越大越淡，看着像在「招手」。
            var phase = MapTrack.PulsePhase(Environment.TickCount64, PulsePeriodMilliseconds);
            var radius = RingRadius + (phase * 12);
            // 画笔没有 Opacity：给画刷复制一份再降透明度，别改动全局主题画刷。
            var ring = accent.Clone();
            ring.Opacity = 0.9 - (phase * 0.7);
            var pen = new Pen(ring, 2);
            dc.DrawEllipse(null, pen, new Point(point.X, point.Y), radius, radius);
            return;
        }

        // 出屏：沿「视口中心 → 目标」打到边上，箭头指过去，永远不出界。
        var anchor = MapTrack.EdgeAnchor(_view, width, height, marker.X, marker.Y, 22);
        DrawArrowHead(dc, new Point(anchor.Point.X, anchor.Point.Y), anchor.AngleDegrees, accent,
            Coat("InkBrush", Brushes.Black), 9);
    }

    private void DrawPlayer(DrawingContext dc, double width, double height)
    {
        if (_playerX is null || _playerY is null) return;

        var point = MapCanvasMath.PixelToScreen(_playerX.Value, _playerY.Value, _view, width, height);
        var accent = Coat("AccentBrush", Brushes.Orange);
        var ink = Coat("InkBrush", Brushes.Black);
        var paper = Coat("CardBrush", Brushes.White);

        if (_playerFacingReady)
        {
            DrawArrowHead(dc, new Point(point.X, point.Y), _playerFacing, accent, ink, 11);
            return;
        }

        // 没有朝向就画个带白边的圆点：深色底图上也能一眼找到自己。
        dc.DrawEllipse(paper, new Pen(ink, 1.5), new Point(point.X, point.Y), 6, 6);
        dc.DrawEllipse(accent, null, new Point(point.X, point.Y), 3.4, 3.4);
    }

    /// <summary>画一个指向 <paramref name="angleDegrees"/>（0 度朝右、顺时针）的箭头，<paramref name="size"/> 是半长。</summary>
    private static void DrawArrowHead(
        DrawingContext dc, Point center, double angleDegrees, Brush fill, Brush edge, double size)
    {
        var angle = angleDegrees * Math.PI / 180.0;
        var cos = Math.Cos(angle);
        var sin = Math.Sin(angle);
        var tip = new Point(center.X + (cos * size), center.Y + (sin * size));
        var back = new Point(center.X - (cos * size * 0.55), center.Y - (sin * size * 0.55));
        var side = size * 0.62;
        var left = new Point(back.X - (sin * side), back.Y + (cos * side));
        var right = new Point(back.X + (sin * side), back.Y - (cos * side));

        var geometry = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(tip, true, true);
            ctx.LineTo(left, true, false);
            ctx.LineTo(right, true, false);
        }

        geometry.Freeze();
        dc.DrawGeometry(fill, new Pen(edge, 1), geometry);
    }
    private void DrawPlateText(DrawingContext dc, string text, double width, double height)
    {
        if (string.IsNullOrEmpty(text)) return;
        var formatted = Format(text, 12, Coat("DimBrush", Brushes.Gray));
        dc.DrawText(formatted, new Point(
            Math.Max(8, (width - formatted.Width) / 2),
            Math.Max(8, (height - formatted.Height) / 2)));
    }

    private void DrawLabel(DrawingContext dc, string text, Point origin, Brush brush)
    {
        var formatted = Format(text, 11, brush);
        // 标签底下垫一块半透明纸，压在点位色块上也能看清（不写裸色值，用主题里的卡片色）。
        var paper = Coat("CardBrush", Brushes.White);
        dc.DrawRectangle(paper, null,
            new Rect(origin.X - 3, origin.Y - 1, formatted.Width + 6, formatted.Height + 2));
        dc.DrawText(formatted, origin);
    }

    /// <summary>点位方块半边长：随缩放收小，最小 1 像素，最大就是常规大小。</summary>
    private static double DotRadiusFor(double zoom) => Math.Clamp(DotRadius * zoom * 6, 1, DotRadius);

    private FormattedText Format(string text, double size, Brush brush) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(UiFontFamily(), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
            size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private FontFamily UiFontFamily() =>
        TryFindResource("UiFont") as FontFamily ?? new FontFamily("Microsoft YaHei UI");

    private Brush Coat(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    // ===== 瓦片缓存 =====

    private BitmapSource? LoadTile(MapTileRef tile)
    {
        if (_layer is null) return null;

        var relative = _layer.Tiles?.TilePath(tile.Level, tile.Row, tile.Col) ?? string.Empty;
        var path = Path.Combine(_assetRoot, relative.Replace('/', Path.DirectorySeparatorChar));
        if (_tileCache.TryGetValue(path, out var cached)) return cached;

        try
        {
            if (!File.Exists(path)) return Miss(path);
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(path, UriKind.Absolute);
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            image.EndInit();
            image.Freeze();
            Remember(path, image);
            return image;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException
            or UriFormatException or ArgumentException or InvalidOperationException)
        {
            return Miss(path);
        }
    }

    private BitmapSource? Miss(string path)
    {
        if (_missingTiles.Add(path) && _missingTiles.Count == 1) TilesMissing?.Invoke(this, EventArgs.Empty);
        return null;
    }

    private void Remember(string key, BitmapSource image)
    {
        _tileCache[key] = image;
        _tileOrder.Add(key);
        while (_tileOrder.Count > TileCacheLimit)
        {
            var oldest = _tileOrder[0];
            _tileOrder.RemoveAt(0);
            if (!string.Equals(oldest, key, StringComparison.OrdinalIgnoreCase)) _tileCache.Remove(oldest);
        }
    }

    // ===== 输入 =====

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (_layer is null) return;
        ZoomAt(e.Delta > 0 ? 1.25 : 0.8, e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (_layer is null) return;
        _dragFrom = e.GetPosition(this);
        _dragView = _view;
        _dragging = true;
        _dragMoved = false;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!_dragging || _layer is null) return;
        var now = e.GetPosition(this);
        if (!_dragMoved && (now - _dragFrom).Length < 3) return;

        _dragMoved = true;
        Cursor = Cursors.SizeAll;
        var dx = (now.X - _dragFrom.X) / _dragView.Zoom;
        var dy = (now.Y - _dragFrom.Y) / _dragView.Zoom;
        _view = new MapView(_dragView.CenterX - dx, _dragView.CenterY - dy, _dragView.Zoom).Clamp(_layer.Size);
        _fitted = false;
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        Cursor = Cursors.Arrow;
        ReleaseMouseCapture();
        e.Handled = true;

        // 拖动过就只是平移，没拖动才算「点了一下」。
        if (_dragMoved || _layer is null) return;

        var position = e.GetPosition(this);
        var hit = MapCanvasMath.HitTest(_visible, position.X, position.Y, _view, ActualWidth, ActualHeight);
        if (hit is null) return;

        _selectedId = hit.Id;
        InvalidateVisual();
        MarkerActivated?.Invoke(this, hit.Id);
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        if (_layer is null) return;
        Fit();
        e.Handled = true;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        if (_layer is null) return;

        // 视口尺寸变了（窗口放大、栏宽变化）就重新贴合一次全图，否则右半边会露出空白。
        _view = MapView.Fit(_layer.Size, Math.Max(info.NewSize.Width, 1), Math.Max(info.NewSize.Height, 1));
        _fitted = true;
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }
}
