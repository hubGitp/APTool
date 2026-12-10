using System.IO;
// System.Windows.Shapes 里也有一个 Path（图形），这里明确指向文件路径那个。
using Path = System.IO.Path;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using XingYuan.Core.Ipc;
using XingYuan.Core.Maps;
using XingYuan.Core.Tasks;

namespace XingYuan.App.Pages;

/// <summary>
/// 地图与路线页：左栏挑点位（搜索 + 类型筛选）、中栏看底图与详情、右栏看执行阶段。
/// 读数据只走 <see cref="MapImporter.LoadPublished"/>（带 manifest 哈希校验的那条路），
/// 底图与展示层读 <c>display/&lt;id&gt;.json</c>，
/// 起任务只走主窗口现成的 StartTask 通道——本页不起进程、不读帧、不自己解析地图包。
/// </summary>
public partial class MapPage : UserControl
{
    /// <summary>
    /// 随包地图产物目录：默认 <c>data/map</c>；同层的 <c>data/map/import</c> 带清单时优先读它
    /// （<c>--map-convert</c> 的产物：既有地图包与 <c>raw/</c> 源文件，也有底图瓦片与 <c>display/</c>）。
    /// </summary>
    private static readonly string MapRoot = ResolveMapRoot();

    /// <summary>点位图标缓存：icon 名 → 小图；没有图标集时返回 null，界面对应位置直接不摆图。</summary>
    private readonly Dictionary<string, ImageSource?> _icons = new(StringComparer.Ordinal);

    /// <summary>按 icon 名从导入根 <c>icons/</c> 读图（32 像素解码：缩放不糊，也不吃内存）。</summary>
    private ImageSource? Icon(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (_icons.TryGetValue(name, out var cached)) return cached;

        ImageSource? image = null;
        var path = Path.Combine(MapRoot, "icons", name + ".png");
        if (File.Exists(path))
        {
            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = 32;
                bitmap.UriSource = new Uri(path, UriKind.Absolute);
                bitmap.EndInit();
                bitmap.Freeze();
                image = bitmap;
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or UriFormatException)
            {
                image = null;
            }
        }

        _icons[name] = image;
        return image;
    }

    /// <summary>清单文件名（<see cref="MapImporter.ManifestFileName"/>），列包时要跳过它。</summary>
    private static readonly string ManifestStem = Path.GetFileNameWithoutExtension(MapImporter.ManifestFileName);

    // App 不引用 Worker 程序集，任务 id 只能写字面量；与 UiText.TaskName 里那一条同源。
    private const string TeleportTaskId = "teleport.go";

    private MainWindow? _host;
    private readonly List<PointRow> _rows = new();
    private MapPackage? _package;
    private MapDisplayLayer? _display;
    private int? _categoryFilter;
    private string _mapId = string.Empty;
    private string? _selectedPointId;
    private string _loadNote = string.Empty;
    /// <summary>这次传送的 runId（P1-02）：只认这条运行的终态，不按任务名猜。</summary>
    private string? _teleportRunId;

    private bool _awaitingTeleport;
    private bool _loaded;

    // ===== 追踪（C2）=====
    private MapWorldFit? _worldFit;
    private string? _trackId;
    private MapRouteTracker? _route;
    private bool _routeDone;
    private double? _playerWx;
    private double? _playerWz;

    // ===== 徽标解法（C4）=====
    private MapSolveBook? _solves;
    private string _solveNote = string.Empty;

    // 重建胶囊时会把 IsChecked 一起设上，那会再触发 Checked 事件：用这个闸门挡住自己造成的假点击。
    private bool _buildingChips;

    public MapPage()
    {
        InitializeComponent();
        // 页面上的固定文案都在这里给一次，XAML 里不留中文句子。
        LeadText.Text = UiText.MapPageLead;
        NoteText.Text = UiText.MapNote;
        SearchPlaceholder.Text = UiText.MapSearchHint;
        ReloadButton.Content = UiText.MapReload;
        PhaseTitleText.Text = UiText.MapPhaseTitle;
        PhaseHintText.Text = UiText.MapPhaseHint;
        NoSelectionText.Text = UiText.MapNoSelection;
        GoButtonText.Text = UiText.MapGoHere;
        CanvasTitleText.Text = UiText.MapCanvasTitle;
        FitButton.Content = UiText.MapFit;
        ZoomInButton.ToolTip = UiText.MapZoomInTip;
        ZoomOutButton.ToolTip = UiText.MapZoomOutTip;
        CanvasHintText.Text = UiText.MapCanvasHint;
        TileWarnText.Text = UiText.MapTileMissing;
        TrackTitleText.Text = UiText.MapTrackTitle;
        TrackButton.Content = UiText.MapTrackFollow;
        TrackCancelButton.Content = UiText.MapTrackCancel;
        TrackRouteButton.Content = UiText.MapTrackRouteStart;
        TrackConfirmButton.Content = UiText.MapTrackConfirmAction;
        RouteEditor.TrackRequested += OnRouteTrackRequested;

        // 画布只回报三件事：点了哪个点位、视野变了、瓦片缺了。
        MapCanvas.MarkerActivated += OnCanvasMarkerActivated;
        MapCanvas.ViewChanged += OnCanvasViewChanged;
        MapCanvas.TilesMissing += OnCanvasTilesMissing;

        ToolTipService.SetShowOnDisabled(GoButton, true);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>主窗口（由主窗口在构造时注入）。</summary>
    public MainWindow? Host
    {
        get => _host;
        set => _host = value;
    }

    private enum PhaseState
    {
        Idle,
        Running,
        Done,
        Failed,
    }

    /// <summary>一个点位 + 它上面那个传送锚点（没有锚点就不能传送）+ 展示层里的同名点位（画布用）。</summary>
    private sealed record PointRow(MapPoint Point, MapTeleport? Anchor, MapDisplayMarker? Shown)
    {
        public bool Teleportable => Anchor is not null;

        public string Title => Shown is { Name.Length: > 0 } shown
            ? shown.Name
            : string.IsNullOrWhiteSpace(Point.Label) ? Point.Id : Point.Label!;

        public bool Matches(string keyword) =>
            Title.Contains(keyword, StringComparison.OrdinalIgnoreCase)
            || Point.Id.Contains(keyword, StringComparison.OrdinalIgnoreCase);
    }

    private PointRow? SelectedRow =>
        _rows.FirstOrDefault(r => string.Equals(r.Point.Id, _selectedPointId, StringComparison.Ordinal));

    // ===== 生命周期 =====

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_host is not null)
        {
            // 先减后加：Loaded 可能在同一窗口里触发多次，重复订阅会让阶段表被刷新两遍。
            _host.AppStateChanged -= OnAppStateChanged;
            _host.AppStateChanged += OnAppStateChanged;
        }

        if (_loaded)
        {
            RefreshState();
            return;
        }

        _loaded = true;
        Reload();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        _host.AppStateChanged -= OnAppStateChanged;
    }

    // ===== 读地图包 =====

    /// <summary>产物目录：有 <c>import/</c> 清单就读 import，否则读默认的 <c>data/map</c>。</summary>
    /// <summary>与诊断包共用同一处解析：import 有清单就用 import，否则用随包目录。</summary>
    private static string ResolveMapRoot() => MapRoots.Resolve(AppContext.BaseDirectory);

    private void Reload()
    {
        _icons.Clear();
        var ids = ListMapIds();
        BuildPackagePanel(ids);
        if (ids.Count == 0)
        {
            ShowLoadFailure(UiText.MapNoPackage);
            return;
        }

        var id = ids.Contains(_mapId, StringComparer.Ordinal) ? _mapId : ids[0];
        LoadMap(id);
    }

    /// <summary>产物目录里的地图包 id（按文件名，跳过清单）。</summary>
    private static List<string> ListMapIds()
    {
        try
        {
            if (!Directory.Exists(MapRoot)) return new List<string>();
            return Directory.EnumerateFiles(MapRoot, "*.json")
                .Select(Path.GetFileNameWithoutExtension)
                .OfType<string>()
                .Where(id => !string.Equals(id, ManifestStem, StringComparison.OrdinalIgnoreCase))
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList();
        }
        catch (IOException)
        {
            return new List<string>();
        }
        catch (UnauthorizedAccessException)
        {
            return new List<string>();
        }
    }

    private void BuildPackagePanel(List<string> ids)
    {
        PackagePanel.Children.Clear();
        _buildingChips = true;
        try
        {
            foreach (var id in ids)
            {
                var chip = new ToggleButton
                {
                    Content = id,
                    Tag = id,
                    Style = (Style)FindResource("SegmentButton"),
                    IsChecked = string.Equals(id, _mapId, StringComparison.Ordinal),
                    Margin = new Thickness(0, 0, 8, 6),
                };
                var captured = id;
                // 勾上就切过去：鼠标点是勾选，读屏/自动化走 TogglePattern 也是勾选，两条路同一处生效。
                chip.Checked += (_, _) =>
                {
                    if (_buildingChips) return;
                    if (string.Equals(_mapId, captured, StringComparison.Ordinal)) return;
                    LoadMap(captured);
                    SyncPackageChecks();
                };
                PackagePanel.Children.Add(chip);
            }
        }
        finally
        {
            _buildingChips = false;
        }
    }

    /// <summary>只对齐勾选态，不重建控件——重建会把正在响应事件的那颗胶囊从树上摘掉。</summary>
    private void SyncPackageChecks()
    {
        _buildingChips = true;
        try
        {
            foreach (var chip in PackagePanel.Children.OfType<ToggleButton>())
            {
                chip.IsChecked = string.Equals(chip.Tag as string, _mapId, StringComparison.Ordinal);
            }
        }
        finally
        {
            _buildingChips = false;
        }
    }

    private void LoadMap(string id)
    {
        _mapId = id;
        RouteEditor.SetMapId(id);
        LoadSolves(id);
        try
        {
            _package = MapImporter.LoadPublished(MapRoot, id);
            _loadNote = UiText.MapPackageOk;
        }
        catch (MapSourceException ex) when (ex.Code == "package-drift")
        {
            ShowLoadFailure(UiText.FailReason("map-package-drift"));
            return;
        }
        catch (MapSourceException ex) when (ex.Code is "package-missing" or "source-missing" or "manifest-missing")
        {
            ShowLoadFailure(UiText.MapNoPackage);
            return;
        }
        catch (MapSourceException)
        {
            ShowLoadFailure(UiText.MapReadFailed);
            return;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            ShowLoadFailure(UiText.MapNoPackage);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or FormatException or InvalidOperationException or ArgumentException)
        {
            ShowLoadFailure(UiText.MapReadFailed);
            return;
        }

        BuildRows();
    }

    /// <summary>校验失败：列表清空、画布退回空态、主按钮禁用，原因用中文说清楚（不显示后台原文）。</summary>
    private void ShowLoadFailure(string reason)
    {
        _package = null;
        _display = null;
        _categoryFilter = null;
        _rows.Clear();
        _selectedPointId = null;
        BuildVerticalIndex();
        _loadNote = reason;
        UpdatePackageState();
        BuildCategoryPanel();
        RefreshCanvas();
        RenderList();
        RenderDetail();
        RenderPhases();
        ShowReason(reason);
    }

    private void UpdatePackageState()
    {
        PackageStateText.Text = _loadNote;
        var packageFile = _package is null ? string.Empty : Path.Combine(MapRoot, _package.MapId + ".json");
        PackagePathText.Text = _package is null ? string.Empty : Path.GetFileName(packageFile);
        PackagePathText.ToolTip = _package is null ? null : packageFile;
    }

    private void BuildRows()
    {
        _rows.Clear();
        _selectedPointId = null;
        _categoryFilter = null;
        _display = LoadDisplay();

        if (_package is not null)
        {
            // 与展示层按 id 对齐：一次建表，4699 个点位也不必逐条线性找。
            var byId = _display is null
                ? new Dictionary<string, MapDisplayMarker>(StringComparer.Ordinal)
                : _display.Markers.ToDictionary(m => m.Id, StringComparer.Ordinal);

            foreach (var point in _package.Points)
            {
                var anchor = _package.Teleports.FirstOrDefault(
                    t => string.Equals(t.PointId, point.Id, StringComparison.Ordinal));
                byId.TryGetValue(point.Id, out var shown);
                _rows.Add(new PointRow(point, anchor, shown));
            }
        }

        BuildVerticalIndex();
        UpdatePackageState();
        BuildCategoryPanel();
        RefreshCanvas();
        RenderList();
        RenderDetail();
        RefreshState();
        RefreshWorldFit();
        _trackId = null;
        _route = null;
        _routeDone = false;
        _playerWx = null;
        _playerWz = null;
        MapCanvas.SetTrack(null);
        MapCanvas.SetPlayer(null, null, false, 0);
        RefreshTrackBar();
    }

    /// <summary>这张图的展示层（底图像素坐标 + 分类 + 名称）；没有就返回 null，画布退回「只能看点位」。</summary>
    private MapDisplayLayer? LoadDisplay()
    {
        var path = Path.Combine(MapRoot, "display", _mapId + ".json");
        try
        {
            if (!File.Exists(path)) return null;
            return MapDisplayLayer.Parse(File.ReadAllText(path), path);
        }
        catch (Exception ex) when (ex is MapSourceException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ===== 左栏：搜索、类型筛选、点位列表 =====

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e) => RenderList();

    private void OnReloadClicked(object sender, RoutedEventArgs e) => Reload();

    private string Keyword => SearchBox.Text?.Trim() ?? string.Empty;

    /// <summary>类型胶囊：只列这张图上真有点的分类，第一颗是「全部类型」。</summary>
    private void BuildCategoryPanel()
    {
        CategoryPanel.Children.Clear();
        CategoryLabel.Text = UiText.MapCategoryLabel;
        var show = _display is { Categories.Count: > 0 };
        CategoryLabel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        CategoryPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
        {
            _categoryFilter = null;
            return;
        }

        _buildingChips = true;
        try
        {
            var counts = _display!.CountByCategory();
            AddCategoryChip(UiText.MapAllCategories, null);
            foreach (var category in _display.Categories)
            {
                if (!counts.TryGetValue(category.Id, out var count) || count <= 0) continue;
                AddCategoryChip(UiText.MapCategoryEntry(category.Name, count), category.Id);
            }
        }
        finally
        {
            _buildingChips = false;
        }
    }

    /// <summary>一颗类型胶囊；<paramref name="category"/> 为空表示「全部类型」。</summary>
    private void AddCategoryChip(string text, int? category)
    {
        var chip = new ToggleButton
        {
            Content = text,
            Tag = category,
            Style = (Style)FindResource("SegmentButton"),
            IsChecked = _categoryFilter == category,
            Margin = new Thickness(0, 0, 6, 6),
        };
        // 勾上就筛：鼠标点是勾选，读屏/自动化走 TogglePattern 也是勾选，两条路同一处生效。
        chip.Checked += (_, _) =>
        {
            if (_buildingChips) return;
            SetCategory(category);
        };
        CategoryPanel.Children.Add(chip);
    }

    private void SetCategory(int? category)
    {
        _categoryFilter = category;
        SyncCategoryChecks();
        RenderList();
        RenderDetail();
    }

    /// <summary>只对齐勾选态，不重建控件——重建会把正在响应事件的那颗胶囊从树上摘掉。</summary>
    private void SyncCategoryChecks()
    {
        _buildingChips = true;
        try
        {
            foreach (var chip in CategoryPanel.Children.OfType<ToggleButton>())
            {
                chip.IsChecked = chip.Tag is int id ? _categoryFilter == id : _categoryFilter is null;
            }
        }
        finally
        {
            _buildingChips = false;
        }
    }

    /// <summary>画布与列表共用一套筛选口径：分类 + 关键词。</summary>
    private bool MatchesFilter(PointRow row)
    {
        if (_categoryFilter is not null && row.Shown?.Category != _categoryFilter) return false;
        var keyword = Keyword;
        return keyword.Length == 0 || row.Matches(keyword);
    }

    private void RenderList()
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;

        var visible = _rows.Where(MatchesFilter).ToList();
        MapCanvas.ApplyFilter(_categoryFilter, Keyword);

        // 画布那边筛掉后会取消选中，这里跟着一起收，列表与详情不留一条已经看不见的点位。
        if (_selectedPointId is not null
            && !visible.Any(r => string.Equals(r.Point.Id, _selectedPointId, StringComparison.Ordinal)))
        {
            _selectedPointId = null;
            MapCanvas.Select(null, false);
            RenderDetail();
        }

        CountText.Text = UiText.MapPointCount(visible.Count);
        PointList.Children.Clear();

        if (visible.Count == 0)
        {
            EmptyText.Text = _package is null
                ? _loadNote
                : Keyword.Length == 0 && _categoryFilter is null ? UiText.MapNoPoints : UiText.MapNoMatch;
            EmptyText.Visibility = Visibility.Visible;
            return;
        }

        EmptyText.Visibility = Visibility.Collapsed;
        foreach (var row in visible) PointList.Children.Add(BuildPointCard(row));
    }

    /// <summary>一行点位：左侧 3px 强调竖条（只给选中行）+ 名称 + 类型小标签 + 分类与坐标小字。</summary>
    private Button BuildPointCard(PointRow row)
    {
        var selected = string.Equals(row.Point.Id, _selectedPointId, StringComparison.Ordinal);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        grid.Children.Add(new Rectangle
        {
            Fill = (Brush)FindResource("AccentBrush"),
            RadiusX = 1.5,
            RadiusY = 1.5,
            Margin = new Thickness(0, 2, 0, 2),
            Visibility = selected ? Visibility.Visible : Visibility.Hidden,
        });

        // 有图标就摆一张 18 像素小图：列表里一眼能认出是宝箱还是传送点。
        var icon = Icon(row.Shown?.Icon);
        if (icon is not null)
        {
            var image = new Image
            {
                Source = icon,
                Width = 18,
                Height = 18,
                Margin = new Thickness(9, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                SnapsToDevicePixels = true,
            };
            Grid.SetColumn(image, 1);
            grid.Children.Add(image);
        }

        var text = new StackPanel { Margin = new Thickness(icon is null ? 9 : 7, 0, 0, 0) };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new TextBlock
        {
            Text = row.Title,
            Style = (Style)FindResource("SectionTitle"),
            Foreground = (Brush)FindResource(selected ? "AccentBrush" : "InkBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        var chip = new Border
        {
            Style = (Style)FindResource("AccentChip"),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = row.Teleportable ? UiText.MapTypeTeleport : UiText.MapTypePoint,
                FontSize = 10,
                Foreground = (Brush)FindResource("Accent2Brush"),
            },
        };
        titleRow.Children.Add(chip);
        text.Children.Add(titleRow);
        text.Children.Add(new TextBlock
        {
            Text = Subtitle(row),
            Style = (Style)FindResource("FieldLabel"),
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        Grid.SetColumn(text, 2);
        grid.Children.Add(text);

        var face = new Border
        {
            Style = (Style)FindResource("ListCard"),
            Margin = new Thickness(0, 0, 0, 6),
            Padding = new Thickness(9, 8, 10, 8),
            Background = (Brush)FindResource(selected ? "AccentTintBrush" : "CardAltBrush"),
            BorderBrush = (Brush)FindResource(selected ? "AccentBrush" : "LineBrush"),
            Child = grid,
        };

        var captured = row;
        // 整行是个按钮：鼠标能点，键盘能 Tab+回车，读屏与自动化也能按名字点进来。
        var card = new Button
        {
            Style = (Style)FindResource("RowButton"),
            Content = face,
            ToolTip = captured.Title,
        };
        AutomationProperties.SetName(card, captured.Title);
        card.Click += (_, _) => SelectPoint(captured.Point.Id, true);
        return card;
    }

    private string Subtitle(PointRow row)
    {
        var coords = $"{row.Point.X:0.##} , {row.Point.Z:0.##}";
        var category = row.Shown is null ? string.Empty : _display?.CategoryPath(row.Shown) ?? string.Empty;
        var head = category.Length == 0 ? coords : $"{category} · {coords}";
        var tail = HeightTail(row.Point.Id, row.Point.Y);
        return tail.Length == 0 ? head : $"{head} · {tail}";
    }

    /// <summary>选一个点位：列表高亮、详情铺开、画布加圈（<paramref name="centerOn"/> 为真时把画布挪过去）。</summary>
    private void SelectPoint(string? id, bool centerOn)
    {
        _selectedPointId = id;
        MapCanvas.Select(id, centerOn);
        RenderList();
        RenderDetail();
    }

    // ===== 中栏：底图画布 =====

    private void RefreshCanvas()
    {
        TileWarnCard.Visibility = Visibility.Collapsed;
        MapCanvas.SetLayer(_display, MapRoot);
        MapCanvas.IconLookup = Icon;
        RefreshZoomReadout();
    }

    private void RefreshZoomReadout() => ZoomText.Text = $"{UiText.MapZoomReadout} {MapCanvas.Zoom * 100:0}%";

    private void OnCanvasMarkerActivated(object? sender, string id) => SelectPoint(id, false);

    private void OnCanvasViewChanged(object? sender, EventArgs e) => RefreshZoomReadout();

    private void OnCanvasTilesMissing(object? sender, EventArgs e) => TileWarnCard.Visibility = Visibility.Visible;

    private void OnZoomInClicked(object sender, RoutedEventArgs e) => MapCanvas.ZoomBy(1.25);

    private void OnZoomOutClicked(object sender, RoutedEventArgs e) => MapCanvas.ZoomBy(0.8);

    private void OnFitClicked(object sender, RoutedEventArgs e) => MapCanvas.Fit();

    // ===== 中栏：点位详情 =====

    private void RenderDetail()
    {
        var row = SelectedRow;
        NoSelectionText.Visibility = row is null ? Visibility.Visible : Visibility.Collapsed;
        DetailScroll.Visibility = row is null ? Visibility.Collapsed : Visibility.Visible;
        DetailActions.Visibility = row is null ? Visibility.Collapsed : Visibility.Visible;

        if (row is not null)
        {
            DetailName.Text = row.Title;
            TypeText.Text = row.Teleportable ? UiText.MapTypeTeleport : UiText.MapTypePoint;
            var category = row.Shown is null ? string.Empty : _display?.CategoryPath(row.Shown) ?? string.Empty;
            CategoryText.Text = category;
            CategoryText.Visibility = category.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            IdText.Text = row.Point.Id;
            CoordText.Text = $"东 {row.Point.X:0.##} 米 · 北 {row.Point.Z:0.##} 米";
            AnchorText.Text = row.Anchor is null
                ? UiText.MapNoTeleportAnchor
                : $"传送锚点 {row.Anchor.Id}：东 {row.Anchor.X:0.##} 米 · 北 {row.Anchor.Z:0.##} 米";
            DescText.Text = row.Teleportable ? UiText.MapPointTeleportable : UiText.MapPointNotTeleportable;

            var note = row.Shown?.Note ?? string.Empty;
            NoteLineText.Text = note;
            NoteLineText.Visibility = note.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            UpdateVerticalDetail();
        }
        RouteEditor.SetCandidate(
            row is null ? null : row.Point.Id,
            row is null ? null : row.Title,
            row is null ? 0 : row.Point.X,
            row is null ? 0 : row.Point.Z);

        RefreshSolve();
        RefreshGoState();
    }

    // ===== 徽标解法（C4）=====

    /// <summary>
    /// 刷新「解法」卡片：当前点位有解法才铺开，没有就整张收起；
    /// 解法文件读坏了只显示中文原因，绝不留半张图。
    /// </summary>
    private void RefreshSolve()
    {
        var row = SelectedRow;
        var entry = row is null ? null : _solves?.Find(row.Point.Id);
        if (row is null || (entry is null && _solveNote.Length == 0))
        {
            SolveCard.Visibility = Visibility.Collapsed;
            SolveView.SetSolve(null);
            return;
        }

        SolveCard.Visibility = Visibility.Visible;
        SolveView.SetSolve(entry);
        SolveView.Visibility = entry is null ? Visibility.Collapsed : Visibility.Visible;

        if (entry is null)
        {
            SolveKindText.Text = UiText.SolveTitle;
            SolveNoteText.Text = UiText.SolveBroken(_solveNote);
            SolveNoteText.Visibility = Visibility.Visible;
            SolveStepsText.Text = string.Empty;
            SolveCard.ToolTip = null;
            return;
        }

        SolveKindText.Text = UiText.SolveKindLine(entry.KindName, entry.Title);
        SolveNoteText.Text = entry.Note;
        SolveNoteText.Visibility = entry.Note.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        SolveStepsText.Text = UiText.SolveSteps(entry.Steps.Count);
        SolveCard.ToolTip = UiText.SolveLegend;
    }

    /// <summary>
    /// 读当前地图的解法示意：先看随包地图产物的 <c>solves/</c>，再看程序目录下的 <c>data/map/solves/</c>。
    /// 没有文件就当这张图没有解法，不算错误。
    /// </summary>
    private void LoadSolves(string id)
    {
        _solves = null;
        _solveNote = string.Empty;
        if (id.Length == 0)
        {
            return;
        }

        var fileName = id + ".json";
        // 与地图包同一处：正式包只读 worker/data/map 那一份，再兜一层随包默认目录（两者相同只读一次）。
        var roots = new[]
            {
                Path.Combine(MapRoot, "solves"),
                Path.Combine(MapRoots.Default(AppContext.BaseDirectory), "solves"),
            }
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            var path = Path.Combine(root, fileName);
            if (!File.Exists(path))
            {
                continue;
            }

            if (MapSolveBook.TryLoadFile(path, out var book, out var reason))
            {
                _solves = book;
                _solveNote = string.Empty;
            }
            else
            {
                _solveNote = reason;
            }

            return;
        }
    }

    /// <summary>主按钮为什么不能点，永远给得出中文理由（禁用也照样能看到提示）。</summary>
    private void RefreshGoState()
    {
        var row = SelectedRow;
        var blocked = _host is null ? "先启动服务"
            : !_host.IsStarted ? "先启动服务"
            : _host.State.TaskRunning ? UiText.FailReason("busy")
            : _package is null ? _loadNote
            : row is null ? UiText.MapNoSelection
            : !row.Teleportable ? UiText.MapNoTeleportAnchor
            : null;

        GoButton.IsEnabled = blocked is null;
        GoButton.ToolTip = blocked;
        GoHintText.Text = blocked ?? string.Empty;
        TrackButton.IsEnabled = row is not null;
        GoHintText.Visibility = blocked is null ? Visibility.Collapsed : Visibility.Visible;
    }

    // ===== 「到这里」：走主窗口现成的 StartTask 通道 =====

    private async void OnGoClicked(object sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        var row = SelectedRow;
        if (row?.Anchor is null)
        {
            ShowReason(row is null ? UiText.MapNoSelection : UiText.MapNoTeleportAnchor);
            return;
        }

        if (_package is null)
        {
            ShowReason(_loadNote);
            return;
        }

        // 参数名与 TeleportModule.TeleportArgs.Parse 一一对应：target = 传送锚点 id（不是点位 id）。
        var data = new JsonObject
        {
            ["taskId"] = TeleportTaskId,
            ["target"] = row.Anchor.Id,
            ["mapId"] = _package.MapId,
        };

        // 显式 mapPath 会让服务把包里的源哈希和磁盘现状比对一遍；包旁没有 raw/<mapId>/ 时
        // 那次比对必然失败，会把“数据其实没问题”误报成 map-package-drift。这时只给 mapId，
        // 服务读的是随包发布的同一份产物（App 与 Worker 的 data/map 由构建逐字节复制）。
        if (CanSendMapPath(_package))
        {
            data["mapPath"] = Path.Combine(MapRoot, _package.MapId + ".json");
        }
        else
        {
            _host.Append("地图包旁没有源文件，改由服务读随包地图（同一份产物）");
        }

        // P1-02：这次运行的唯一标识来自回包里的 runId。终态按 runId 认领，
        // 快照里留着的上一次传送成功（lastTask / lastStatus）不会被当成这一回的结论。
        _awaitingTeleport = true;
        _teleportRunId = null;
        RenderPhases(PhaseState.Running);
        ShowReason(string.Empty);

        var reply = await _host.RequestAsync(Methods.StartTask, data, TimeSpan.FromSeconds(8));
        if (reply is null)
        {
            // 回包超时或断连：不知道这次跑没跑起来。既不猜成功也不猜失败，
            // 重新点一次「到这里」就是重新查询的入口（P1-02）。
            _awaitingTeleport = false;
            RenderPhases();
            ShowReason(UiText.MapResultUnknown);
            RefreshGoState();
            return;
        }

        _teleportRunId = reply.Data?["runId"] is JsonValue value && value.TryGetValue<string>(out var runId)
            ? runId
            : null;

        if (reply.Error is not null)
        {
            _awaitingTeleport = false;
            RenderPhases();
            var rejected = MappedReason(reply.Error);
            ShowReason(rejected.Length > 0 ? rejected : UiText.MapStartRejected);
            RefreshGoState();
            return;
        }

        RefreshGoState();
        RefreshState();
    }

    /// <summary>包旁的源文件能否逐份找到（与 TeleportModule.Drift 的定位顺序一致）。</summary>
    private static bool CanSendMapPath(MapPackage package)
    {
        foreach (var source in package.Sources)
        {
            if (File.Exists(Path.Combine(MapRoot, "raw", package.MapId, source.Path))) continue;
            if (File.Exists(Path.Combine(MapRoot, source.Path))) continue;
            return false;
        }

        return true;
    }

    // ===== C2 追踪：我在哪、追哪个点、沿路走 =====

    /// <summary>用展示层点位解出「世界米 → 底图像素」的仿射换算；解不出来就是 null，追踪时照实说没有定位。</summary>
    private void RefreshWorldFit()
    {
        _worldFit = MapWorldFit.TryFit(_display?.Markers, out var fit, out _) ? fit : null;
    }

    /// <summary>自定义路线（C3）：面板组好站点后交给同一个追踪器，到站自动推进。</summary>
    private void OnRouteTrackRequested(object? sender, IReadOnlyList<MapRouteStop> stops)
    {
        if (stops.Count == 0)
        {
            return;
        }

        _routeDone = false;
        _route = new MapRouteTracker(stops, MapTrack.DefaultArriveRadiusMeters, _confirmStops);
        _trackId = stops[0].MarkerId;
        MapCanvas.SetTrack(_trackId);
        RouteEditor.ShowStatus(UiText.RouteTracking(RouteEditor.RouteName));
        RefreshTrackBar();
        PushPlayer();
    }

    private void OnTrackClicked(object sender, RoutedEventArgs e)
    {
        if (SelectedRow?.Point.Id is not { } id) return;

        _routeDone = false;
        _trackId = string.Equals(_trackId, id, StringComparison.Ordinal) ? null : id;
        if (_trackId is null) ForgetLayerHints();
        _route = null;
        MapCanvas.SetTrack(_trackId);
        RefreshTrackBar();
        PushPlayer();
    }

    private void OnTrackCancelClicked(object sender, RoutedEventArgs e)
    {
        _trackId = null;
        _route = null;
        _routeDone = false;
        MapCanvas.SetTrack(null);
        ForgetLayerHints();
        RefreshTrackBar();
    }

    /// <summary>
    /// 叠层站点的确认（P1-05）：只推进当前这一站，推完立刻按新位置重算，
    /// 下一站若也是叠层站会再问一次。
    /// </summary>
    private void OnTrackConfirmClicked(object sender, RoutedEventArgs e)
    {
        if (_route?.Confirm() != true) return;
        PushPlayer();
    }

    /// <summary>按当前筛选后的列表顺序走一遍：进 6 米自动推进，走完给「全程走完」。</summary>
    private void OnTrackRouteClicked(object sender, RoutedEventArgs e)
    {
        if (_route is not null)
        {
            _route = null;
            _trackId = null;
            MapCanvas.SetTrack(null);
            ForgetLayerHints();
            RefreshTrackBar();
            return;
        }

        var stops = new List<MapRouteStop>();
        foreach (var row in _rows.Where(MatchesFilter))
        {
            if (row.Shown is not { } marker) continue;
            stops.Add(new MapRouteStop(row.Point.Id, row.Title, marker.WorldX, marker.WorldZ));
        }

        if (stops.Count == 0)
        {
            TrackCard.Visibility = Visibility.Visible;
            TrackTargetText.Text = UiText.MapTrackTitle;
            TrackDistanceText.Visibility = Visibility.Collapsed;
            TrackWhyText.Text = UiText.MapTrackNoRoute;
            TrackWhyText.Visibility = Visibility.Visible;
            return;
        }

        _routeDone = false;
        _route = new MapRouteTracker(stops, MapTrack.DefaultArriveRadiusMeters, _confirmStops);
        _trackId = stops[0].MarkerId;
        ForgetLayerHints();
        MapCanvas.SetTrack(_trackId);
        RefreshTrackBar();
        PushPlayer();
    }

    /// <summary>把「我在哪」推进画布，并顺带算距离与路线进度。状态每次变化都走这里。</summary>
    private void PushPlayer()
    {
        var state = _host?.State;
        if (state is not { HasPosition: true } || _worldFit is null
            || state.PositionX is not { } wx || state.PositionZ is not { } wz
            || (state.PositionMapId is { Length: > 0 } mapId && !string.Equals(mapId, _mapId, StringComparison.Ordinal)))
        {
            // 没定位、换算解不出、或者定位认的是别的图：一律不画人，免得把人甩到另一张图上。
            _playerWx = null;
            _playerWz = null;
            MapCanvas.SetPlayer(null, null, false, 0);
            RefreshTrackBar();
            return;
        }

        var pixel = _worldFit.ToPixel(wx, wz);
        MapCanvas.SetPlayer(pixel.X, pixel.Y, state.PositionFacingAvailable, state.PositionFacing);
        _playerWx = wx;
        _playerWz = wz;

        if (_route is not null)
        {
            var progress = _route.Update(wx, wz);
            if (progress.Finished)
            {
                _route = null;
                _routeDone = true;
                _trackId = null;
                MapCanvas.SetTrack(null);
            }
            else if (!string.Equals(_trackId, progress.Stop?.MarkerId, StringComparison.Ordinal))
            {
                _trackId = progress.Stop?.MarkerId;
                MapCanvas.SetTrack(_trackId);
            }
        }

        RefreshTrackBar();
    }

    private void RefreshTrackBar()
    {
        if (_trackId is null && _route is null && !_routeDone)
        {
            TrackCard.Visibility = Visibility.Collapsed;
            return;
        }

        TrackCard.Visibility = Visibility.Visible;
        SyncFastPoll();
        TrackRouteButton.Content = _route is null ? UiText.MapTrackRouteStart : UiText.MapTrackRouteStop;

        // 确认按钮只在真等着确认时出现：读屏与视线都不会被一个常驻的灰按钮误导（P1-05）。
        TrackConfirmButton.Visibility = _route is { AwaitingConfirm: true }
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (_routeDone)
        {
            TrackTargetText.Text = UiText.MapTrackTitle;
            TrackDistanceText.Text = UiText.MapTrackRouteDone;
            TrackDistanceText.Visibility = Visibility.Visible;
            TrackWhyText.Visibility = Visibility.Collapsed;
            return;
        }

        var marker = TrackedMarker();
        TrackTargetText.Text = marker is null
            ? UiText.MapTrackTitle
            : UiText.MapTrackTarget(string.IsNullOrWhiteSpace(marker.Name) ? marker.Id : marker.Name);

        var state = _host?.State;
        if (_playerWx is not { } px || _playerWz is not { } pz || marker is null)
        {
            TrackDistanceText.Visibility = Visibility.Collapsed;
            TrackWhyText.Text = state is { HasPosition: true } && _worldFit is null
                ? UiText.MapTrackNoPosition
                : UiText.MapPositionWhy(state?.PositionReason);
            TrackWhyText.Visibility = Visibility.Visible;
            return;
        }

        var meters = MapTrack.DistanceMeters(px, pz, marker.WorldX, marker.WorldZ);
        TrackDistanceText.Text = _route is null
            ? (meters <= MapTrack.DefaultArriveRadiusMeters
                ? UiText.MapTrackArrived
                : UiText.MapTrackDistance((int)Math.Ceiling(meters)))
            : UiText.MapTrackRouteLine(
                _route.Index + 1, _route.Total, (int)Math.Ceiling(_route.RemainingMeters(px, pz)));
        TrackDistanceText.Visibility = Visibility.Visible;

        if (_route is { AwaitingConfirm: true })
        {
            // 叠层站点：平面到了，但没法判断是否在同一层，停在这里等一次明确确认（P1-05）。
            TrackWhyText.Text = UiText.MapTrackConfirmLayer;
            TrackWhyText.Visibility = Visibility.Visible;
            return;
        }

        var layerHint = LayerHint(marker.Id, meters);
        TrackWhyText.Text = layerHint;
        TrackWhyText.Visibility = layerHint.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private MapDisplayMarker? TrackedMarker() =>
        _trackId is null
            ? null
            : _display?.Markers.FirstOrDefault(m => string.Equals(m.Id, _trackId, StringComparison.Ordinal));

    /// <summary>追踪时把状态轮询抬到 1 秒（要「我在哪」），取消后按运行状态回落。</summary>
    private void SyncFastPoll()
    {
        if (_host is not null)
        {
            _host.FastStatePoll = _trackId is not null || _route is not null;
        }
    }

    // ===== 右栏：执行阶段 =====

    private void OnAppStateChanged()
    {
        RefreshGoState();
        PushPlayer();
        RefreshState();
    }

    /// <summary>
    /// 阶段只能从服务回报推：AppState 里有 runningTask / lastStatus / lastReason，没有逐阶段进度。
    /// 拿不到就保持「等待开始」，绝不补一个看似成功的状态。
    /// </summary>
    private void RefreshState()
    {
        if (_host is null)
        {
            RenderPhases();
            return;
        }

        var state = _host.State;
        if (string.Equals(state.RunningTask, TeleportTaskId, StringComparison.Ordinal))
        {
            _awaitingTeleport = true;
            RenderPhases(PhaseState.Running);
            ShowReason(string.Empty);
            return;
        }

        if (!_awaitingTeleport) return;

        // P1-02：终态只按 runId 认领。来源两处——服务最近结果（lastRunId / lastStatus，
        // 覆盖刚结束、台账还没落盘的错误）与运行台账最近几条（覆盖被后续任务顶掉的情况）。
        if (!TryOwnOutcome(state, out var status, out var reasonText)) return;

        var baseReason = BaseReason(reasonText);
        switch (status)
        {
            case "Succeeded" when baseReason == TeleportReasons.ArrivalUnverified:
                // 已回到世界但落点没核验：前两段算过，到达确认不算过。
                RenderPhases(PhaseState.Done, PhaseState.Done);
                ShowReason(MappedReason(reasonText));
                break;
            case "Succeeded":
                RenderPhases(PhaseState.Done, PhaseState.Done, PhaseState.Done);
                ShowReason(string.Empty);
                break;
            case "Failed":
                var index = FailedPhaseIndex(baseReason);
                if (index < 0)
                {
                    RenderPhases();
                }
                else
                {
                    var states = new[] { PhaseState.Done, PhaseState.Done, PhaseState.Done };
                    for (var i = 0; i < states.Length; i++)
                    {
                        states[i] = i < index ? PhaseState.Done : i == index ? PhaseState.Failed : PhaseState.Idle;
                    }

                    RenderPhases(states);
                }

                var reason = MappedReason(reasonText);
                ShowReason(reason.Length > 0 ? reason : UiText.MapFailUnreadable);
                break;
            case "Canceled":
                RenderPhases();
                ShowReason(UiText.MapRunCanceled);
                break;
            default:
                return;
        }

        _awaitingTeleport = false;
    }

    private void RenderPhases(params PhaseState[] states)
    {
        var names = new[] { UiText.MapPhaseRecognize, UiText.MapPhaseMove, UiText.MapPhaseArrive };
        PhaseList.Children.Clear();
        for (var i = 0; i < names.Length; i++)
        {
            var phase = i < states.Length ? states[i] : PhaseState.Idle;
            PhaseList.Children.Add(BuildPhaseRow(names[i], phase, i == names.Length - 1));
        }
    }

    /// <summary>一个阶段：状态点 + 阶段名 + 状态词，三者同时表意（不靠颜色单独说话）。</summary>
    private Grid BuildPhaseRow(string name, PhaseState phase, bool last)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, last ? 0 : 9) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var dot = new Ellipse
        {
            Style = (Style)FindResource("StatusDot"),
            Margin = new Thickness(0, 0, 8, 0),
            Fill = (Brush)FindResource(phase switch
            {
                PhaseState.Running => "WaitBrush",
                PhaseState.Done => "OkBrush",
                PhaseState.Failed => "ErrBrush",
                _ => "FaintBrush",
            }),
        };
        grid.Children.Add(dot);

        var title = new TextBlock
        {
            Text = name,
            Style = (Style)FindResource("SectionTitle"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);

        var word = new TextBlock
        {
            Text = phase switch
            {
                PhaseState.Running => UiText.MapPhaseRunning,
                PhaseState.Done => UiText.MapPhaseDone,
                PhaseState.Failed => UiText.MapPhaseFailed,
                _ => UiText.MapPhaseIdle,
            },
            Style = (Style)FindResource("FieldLabel"),
            Foreground = (Brush)FindResource(phase switch
            {
                PhaseState.Running => "DimBrush",
                PhaseState.Done => "OkBrush",
                PhaseState.Failed => "ErrBrush",
                _ => "FaintBrush",
            }),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(word, 2);
        grid.Children.Add(word);
        return grid;
    }

    private void ShowReason(string? text)
    {
        ReasonText.Text = string.IsNullOrEmpty(text) ? "--" : text;
        ReasonCard.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>失败原因落在哪一段：用它把「已完成／失败／等待开始」摆对，不猜也不补成功。</summary>
    private static int FailedPhaseIndex(string baseReason) => baseReason switch
    {
        TeleportReasons.MapNotOpen or TeleportReasons.MapViewUnexpected or TeleportReasons.AnchorsMissing
            or TeleportReasons.TemplatesMissing or TeleportReasons.TemplatesUnreadable or TeleportReasons.TemplatesInvalid
            or TeleportReasons.PackageMissing or TeleportReasons.PackageDrift
            or TeleportReasons.NoFrame => 0,
        TeleportReasons.TargetNotInView or TeleportReasons.NodeNotFound or TeleportReasons.NodeAmbiguous
            or TeleportReasons.NodeInvalid or TeleportReasons.ScanGridInvalid
            or TeleportReasons.ScanTimeout or TeleportReasons.CalibrationInsufficient
            or TeleportReasons.CalibrationResidual or TeleportReasons.CalibrationDegenerate
            or TeleportReasons.ConfirmPanelMissing or TeleportReasons.ConfirmNoEffect
            or TeleportReasons.Timeout => 1,
        TeleportReasons.ArrivalMismatch or TeleportReasons.ArrivalUnconfirmed
            or TeleportReasons.ArrivalUnverified => 2,
        _ => -1,
    };

    /// <summary>
    /// 取这次传送自己的终态（P1-02）。有 runId 就只认 runId；没有（老服务不回 runId）
    /// 才退回按任务名认领。返回 false 表示「还没有我这次的结论」——保持等待开始，
    /// 绝不拿快照里别人的、或者上一次的结论顶上。
    /// </summary>
    private bool TryOwnOutcome(AppState state, out string status, out string? reason)
    {
        status = string.Empty;
        reason = null;

        if (string.IsNullOrEmpty(_teleportRunId))
        {
            if (!string.Equals(state.LastTask, TeleportTaskId, StringComparison.Ordinal)
                || string.IsNullOrEmpty(state.LastStatus))
            {
                return false;
            }

            status = state.LastStatus;
            reason = state.LastReason;
            return true;
        }

        if (string.Equals(state.LastRunId, _teleportRunId, StringComparison.Ordinal)
            && !string.IsNullOrEmpty(state.LastStatus))
        {
            status = state.LastStatus;
            reason = state.LastReason;
            return true;
        }

        var mine = state.Recent.FirstOrDefault(r => string.Equals(r.RunId, _teleportRunId, StringComparison.Ordinal));
        if (mine is not null && mine.HasEnd && !string.IsNullOrEmpty(mine.Status))
        {
            status = mine.Status;
            reason = mine.Error;
            return true;
        }

        // 服务已经有别人的结论、台账最近几条里也找不到我这条：这条结论不会再有，
        // 照实说结果未知，而不是一直挂着「等待开始」（P1-02）。
        if (!string.IsNullOrEmpty(state.LastRunId) || state.Recent.Count > 0)
        {
            _awaitingTeleport = false;
            RenderPhases();
            ShowReason(UiText.MapResultLost);
        }

        return false;
    }

    // ===== 原因说法 =====

    /// <summary>取基名（<c>arrival-mismatch:12.3</c> → <c>arrival-mismatch</c>），先剥台账的 <c>&lt;taskId&gt;: </c> 前缀。</summary>
    private static string BaseReason(string? raw)
    {
        var text = Stripped(raw);
        var colon = text.IndexOf(':');
        return colon < 0 ? text : text[..colon];
    }

    /// <summary>与 <see cref="UiText.FailReason"/> 里剥前缀的口径一致。</summary>
    private static string Stripped(string? raw)
    {
        var text = raw?.Trim() ?? string.Empty;
        var sep = text.IndexOf(": ", StringComparison.Ordinal);
        if (sep <= 0) return text;
        for (var i = 0; i < sep; i++)
        {
            if (!char.IsLetterOrDigit(text[i]) && text[i] != '.' && text[i] != '_' && text[i] != '-') return text;
        }

        return text[(sep + 2)..];
    }

    /// <summary>只上中文：UiText 里没有中文说法的原因宁可空着，也不把后台原文摆到界面上。</summary>
    private static string MappedReason(string? raw)
    {
        var mapped = UiText.FailReason(raw);
        if (string.IsNullOrEmpty(mapped)) return string.Empty;
        return string.Equals(mapped, Stripped(raw), StringComparison.OrdinalIgnoreCase) ? string.Empty : mapped;
    }
}
