using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using XingYuan.Core.Maps;

namespace XingYuan.App.Pages;

/// <summary>
/// 路线页签的整块内容（对齐参考软件）：内置路线列表 → 路线详情 → 我的路线（新建/编辑/删除）→ 导入导出。
/// 数据只有两个来源：地图包里的 <c>routes.json</c>（只读）与本机 <c>custom-routes.json</c>（可写）。
/// 面板不碰地图渲染：定位、高亮、按路线追踪都通过事件交给地图页。
/// 文案全部走 <see cref="UiText"/>，颜色与圆角只引用 Themes 的键。
/// </summary>
public partial class RoutePanel : UserControl
{
    /// <summary>自定义路线库文件名（放用户目录，跟地图包无关）。</summary>
    private const string CustomStoreFileName = "custom-routes.json";

    /// <summary>自定义路线库的 schema 版本。</summary>
    private const int CustomStoreSchema = 1;

    private static readonly JsonSerializerOptions StoreJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>地图产物根：内置路线的 routes.json 与 icons/ 都在这里，解析规则与地图页同一处。</summary>
    private static readonly string MapRoot = MapRoots.Resolve(AppContext.BaseDirectory);

    private static readonly string CustomStorePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XingYuan", CustomStoreFileName);

    private readonly List<MapRouteStop> _stops = new();
    private readonly List<MapRouteFile> _custom = new();
    private readonly Dictionary<string, ImageSource?> _icons = new(StringComparer.Ordinal);

    private IReadOnlyList<MapBuiltinRoute> _routes = Array.Empty<MapBuiltinRoute>();
    private MapDisplayLayer? _layer;
    private string _mapId = string.Empty;
    private string? _candidateId;
    private string _candidateName = string.Empty;
    private double _candidateX;
    private double _candidateZ;
    private MapBuiltinRoute? _selectedBuiltin;
    private int _selectedCustomIndex = -1;
    private bool _editing;
    private int _editingIndex = -1;
    private bool _customLoaded;

    public RoutePanel()
    {
        InitializeComponent();
        InitTexts();
        LoadCustomRoutes();
        Rebuild();
    }

    /// <summary>用户点了「按这条路线追踪」，参数是当时的站点快照。</summary>
    public event EventHandler<IReadOnlyList<MapRouteStop>>? TrackRequested;

    /// <summary>用户点了详情里的站点/分段：参数是 marker id，地图页把镜头挪过去并选中。</summary>
    public event EventHandler<string>? LocateRequested;

    /// <summary>选中的路线在当前图上的全部 marker id；传 null 表示取消高亮。</summary>
    public event EventHandler<IReadOnlyList<string>>? HighlightRequested;

    /// <summary>当前编辑缓冲里的站点序列（只读快照，外部不要改）。</summary>
    public IReadOnlyList<MapRouteStop> Stops => _stops;

    /// <summary>路线名；空着就用默认名，绝不写空串进文件。</summary>
    public string RouteName =>
        NameBox.Text?.Trim() is { Length: > 0 } name ? name : MapRouteFile.DefaultName;

    /// <summary>换地图时清空：站点坐标属于上一张图，留着会把人指到别处。</summary>
    public void SetMapId(string? mapId)
    {
        var clean = mapId ?? string.Empty;
        if (string.Equals(clean, _mapId, StringComparison.Ordinal))
        {
            return;
        }

        _mapId = clean;
        _stops.Clear();
        CodeBox.Text = string.Empty;
        StatusText.Text = string.Empty;
        _editing = false;
        _editingIndex = -1;
        _selectedBuiltin = null;
        _selectedCustomIndex = -1;
        RaiseHighlight(null);
        Rebuild();
    }

    /// <summary>地图页把「当前选中的点位」交给面板，加按钮才有东西可加。</summary>
    public void SetCandidate(string? id, string? name, double worldX, double worldZ)
    {
        _candidateId = id;
        _candidateName = name ?? string.Empty;
        _candidateX = worldX;
        _candidateZ = worldZ;
        CandidateText.Text = UiText.RouteCandidate(id is null ? null : _candidateName);
        SyncStops();
    }

    /// <summary>让地图页在追踪结束/切站时也能往这里写一句状态。</summary>
    public void ShowStatus(string text) => StatusText.Text = text;

    /// <summary>
    /// 换图/换包时调用：展示层用来把内置路线的 id 换成名字与世界坐标，
    /// routes 是全部内置路线（没有 routes.json 时传空表即可，界面显示空提示）。
    /// </summary>
    public void SetContext(MapDisplayLayer? layer, IReadOnlyList<MapBuiltinRoute>? routes)
    {
        _layer = layer;
        _routes = routes ?? Array.Empty<MapBuiltinRoute>();

        // 路线表跟着地图包一起换：之前选中的那条可能已经不在表里了，一律回到未选中。
        _selectedBuiltin = null;
        _selectedCustomIndex = -1;
        _editing = false;
        _editingIndex = -1;
        RaiseHighlight(null);
        Rebuild();
    }

    private void InitTexts()
    {
        TitleText.Text = UiText.RouteTitle;
        NewButton.Content = UiText.RouteNew;
        HintText.Text = UiText.RoutePanelHint;
        BuiltinEmpty.Text = UiText.RouteBuiltinEmpty;
        MineEmpty.Text = UiText.RouteMineEmpty;
        DetailHint.Text = UiText.RouteDetailHint;
        EditLabel.Text = UiText.RouteEditSection;
        NameLabel.Text = UiText.RouteNameLabel;
        NameBox.Text = MapRouteFile.DefaultName;
        CandidateText.Text = UiText.RouteCandidate(null);
        EmptyText.Text = UiText.RouteEditEmptyHint;
        AddButton.Content = UiText.RouteAddCurrent;
        ClearButton.Content = UiText.RouteClear;
        SaveButton.Content = UiText.RouteSave;
        CancelButton.Content = UiText.RouteCancel;
        ImportLabel.Text = UiText.RouteImportSection;
        CodeLabel.Text = UiText.RouteCodeLabel;
        PasteCodeButton.Content = UiText.RoutePasteCode;
        ImportButton.Content = UiText.RouteImport;
        TrackRouteButton.Content = UiText.RouteTrackThis;
        CopyCodeButton.Content = UiText.RouteCopyCode;
        ExportButton.Content = UiText.RouteExport;
        EditRouteButton.Content = UiText.RouteEditButton;
        RenameButton.Content = UiText.RouteRename;
        DeleteRouteButton.Content = UiText.RouteDelete;
        CopyCodeButton.ToolTip = UiText.RouteNoShare;
        ExportButton.ToolTip = UiText.RouteNoShare;
    }

    private void Rebuild()
    {
        BuildBuiltinList();
        BuildCustomList();
        SyncStops();
        SyncPanels();
    }

    // ===== 列表 =====

    private void BuildBuiltinList()
    {
        BuiltinList.Children.Clear();
        var visible = MapRouteLibrary.ForMap(_routes, _mapId);
        BuiltinLabel.Text = UiText.RouteSectionCount(UiText.RouteBuiltinSection, visible.Count);

        foreach (var route in visible)
        {
            var count = MapCount(route, _mapId);
            var selected = _selectedBuiltin is { } current
                && string.Equals(current.Key, route.Key, StringComparison.Ordinal);
            var target = route;
            BuiltinList.Children.Add(BuildRouteRow(
                route.Icon,
                null,
                route.Name,
                route.Desc ?? string.Empty,
                UiText.RoutePointCount(count),
                selected,
                () => SelectBuiltin(target),
                null,
                route.Desc));
        }

        BuiltinEmpty.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BuildCustomList()
    {
        MineList.Children.Clear();

        // 只列当前地图的自定义路线：站点坐标是这张图的，混在一起会指错位置。
        var visible = new List<int>();
        for (var i = 0; i < _custom.Count; i++)
        {
            if (string.Equals(_custom[i].MapId, _mapId, StringComparison.Ordinal))
            {
                visible.Add(i);
            }
        }

        MineLabel.Text = UiText.RouteSectionCount(UiText.RouteMineSection, visible.Count);
        foreach (var index in visible)
        {
            var route = _custom[index];
            var captured = index;
            MineList.Children.Add(BuildRouteRow(
                null,
                (Brush)FindResource("AccentBrush"),
                route.Name,
                string.Empty,
                UiText.RouteCount(route.Stops.Count),
                _selectedCustomIndex == index,
                () => SelectCustom(captured),
                () => DeleteCustom(captured),
                null));
        }

        MineEmpty.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 内置与自定义共用一行（对齐参考软件 RouteRow）：图标位 + 名称/描述 + 右侧点数，行高 44。
    /// 整行是一个 RowButton，选中/悬停只换背后那层底色，行内右侧可再挂一个删除小按钮。
    /// </summary>
    private FrameworkElement BuildRouteRow(
        string? icon,
        Brush? dot,
        string title,
        string subtitle,
        string tail,
        bool selected,
        Action select,
        Action? delete,
        string? tip)
    {
        var host = new Grid { Height = 44, Margin = new Thickness(0, 1, 0, 1) };
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var highlight = new Border
        {
            CornerRadius = (CornerRadius)FindResource("PillCornerRadius"),
            Background = selected ? (Brush)FindResource("AccentTintBrush") : Brushes.Transparent,
        };
        Grid.SetColumnSpan(highlight, 2);
        host.Children.Add(highlight);

        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var slot = BuildIconSlot(icon, dot);
        slot.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(slot, 0);
        content.Children.Add(slot);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = title,
            Style = StyleOf("SectionTitle"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (subtitle.Length > 0)
        {
            text.Children.Add(new TextBlock
            {
                Text = subtitle,
                Style = StyleOf("FieldLabel"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, 0, 0),
            });
        }

        Grid.SetColumn(text, 1);
        content.Children.Add(text);

        var tailText = new TextBlock
        {
            Text = tail,
            Style = StyleOf("FieldLabel"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 4, 0),
        };
        Grid.SetColumn(tailText, 2);
        content.Children.Add(tailText);

        var button = new Button
        {
            Style = StyleOf("RowButton"),
            Content = content,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        if (!string.IsNullOrEmpty(tip))
        {
            button.ToolTip = tip;
        }

        AutomationProperties.SetName(button, title);
        button.Click += (_, _) => select();
        button.MouseEnter += (_, _) =>
        {
            if (!selected)
            {
                highlight.Background = (Brush)FindResource("NavHoverBrush");
            }
        };
        button.MouseLeave += (_, _) =>
        {
            highlight.Background = selected ? (Brush)FindResource("AccentTintBrush") : Brushes.Transparent;
        };
        host.Children.Add(button);

        if (delete is not null)
        {
            var remove = new Button
            {
                Content = UiText.RouteDelete,
                Style = StyleOf("GhostButton"),
                FontSize = 11,
                Height = 24,
                Padding = new Thickness(8, 0, 8, 0),
                Margin = new Thickness(4, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(remove, 1);
            AutomationProperties.SetName(remove, UiText.RouteDeleteNamed(title));
            remove.Click += (_, _) => delete();
            host.Children.Add(remove);
        }

        return host;
    }

    /// <summary>图标位：有图标图就摆图，没有就退回一个路线色点（内置路线暂无配色时用主题强调色）。</summary>
    private Border BuildIconSlot(string? icon, Brush? dot)
    {
        var slot = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = (CornerRadius)FindResource("PillCornerRadius"),
            Background = (Brush)FindResource("AccentTintBrush"),
            BorderBrush = (Brush)FindResource("LineBrush"),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var image = Icon(icon);
        if (image is null)
        {
            slot.Child = new System.Windows.Shapes.Ellipse
            {
                Width = 10,
                Height = 10,
                Fill = dot ?? (Brush)FindResource("AccentBrush"),
            };
            return slot;
        }

        slot.Child = new Image { Source = image, Width = 20, Height = 20, Stretch = Stretch.Uniform };
        return slot;
    }

    /// <summary>按 icon 名从地图根 <c>icons/</c> 读图（32 像素解码，与地图页同一套）；读不到返回 null。</summary>
    private ImageSource? Icon(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        if (_icons.TryGetValue(name, out var cached))
        {
            return cached;
        }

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
            catch (Exception ex) when (ex is IOException or NotSupportedException or UriFormatException or ArgumentException)
            {
                image = null;
            }
        }

        _icons[name] = image;
        return image;
    }

    // ===== 详情 =====

    private MapRouteFile? SelectedCustom =>
        _selectedCustomIndex >= 0 && _selectedCustomIndex < _custom.Count ? _custom[_selectedCustomIndex] : null;

    private void SyncPanels()
    {
        var hasSelection = _selectedBuiltin is not null || SelectedCustom is not null;
        DetailPanel.Visibility = !_editing && hasSelection ? Visibility.Visible : Visibility.Collapsed;
        EditPanel.Visibility = _editing ? Visibility.Visible : Visibility.Collapsed;

        if (!hasSelection || _editing)
        {
            SegList.Children.Clear();
            return;
        }

        BuildDetail();
    }

    private void BuildDetail()
    {
        SegList.Children.Clear();

        if (_selectedBuiltin is { } builtin)
        {
            var count = MapCount(builtin, _mapId);
            DetailName.Text = builtin.Name;
            DetailCount.Text = UiText.RouteCount(count);
            ShowOptionalText(DetailDesc, builtin.Desc);
            BuildBuiltinSegs(builtin);
            SyncActions(canTrack: count > 0, custom: false);
            return;
        }

        if (SelectedCustom is { } route)
        {
            DetailName.Text = route.Name;
            DetailCount.Text = UiText.RouteCount(route.Stops.Count);
            ShowOptionalText(DetailDesc, UiText.RouteMapLine(route.MapId));
            for (var i = 0; i < route.Stops.Count; i++)
            {
                var stop = route.Stops[i];
                var line = UiText.RouteStopLine(i + 1, stop.Name);
                SegList.Children.Add(BuildLinkRow(line, line, stop.MarkerId));
            }

            SyncActions(canTrack: route.Stops.Count > 0, custom: true);
        }
    }

    private void BuildBuiltinSegs(MapBuiltinRoute route)
    {
        var segs = route.SegsOf(_mapId);
        for (var i = 0; i < segs.Count; i++)
        {
            var seg = segs[i];
            var name = seg.Name.Length > 0 ? seg.Name : UiText.RouteSegName(i + 1);
            var line = UiText.RouteSegLine(name, seg.Order.Count);
            // 点分段 = 跳到该段起点（参考软件同口径：段头定位到起点站）。
            var target = seg.Order.Count == 0 ? null : seg.Order[Math.Clamp(seg.Start, 0, seg.Order.Count - 1)];
            SegList.Children.Add(BuildLinkRow(line, line, target));
        }

        // 只有点位、没有分段的数据：至少说明这张图上有几个站，不让详情区空着。
        if (segs.Count == 0 && route.MarkersOf(_mapId).Count > 0)
        {
            var markers = route.MarkersOf(_mapId);
            SegList.Children.Add(BuildLinkRow(
                UiText.RouteSegLine(UiText.RouteAllMarkers, markers.Count),
                UiText.RouteAllMarkers,
                markers[0]));
        }
    }

    /// <summary>详情里的一行：可点的走定位（markerId 为空就只是文字），样式与列表行同一套。</summary>
    private FrameworkElement BuildLinkRow(string text, string automationName, string? markerId)
    {
        if (string.IsNullOrEmpty(markerId))
        {
            return new TextBlock
            {
                Text = text,
                Style = StyleOf("FieldLabel"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(2, 3, 2, 3),
            };
        }

        var label = new TextBlock
        {
            Text = text,
            Style = StyleOf("FieldLabel"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var button = new Button
        {
            Style = StyleOf("RowButton"),
            Content = label,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 1, 0, 1),
        };
        AutomationProperties.SetName(button, automationName);
        button.Click += (_, _) => RaiseLocate(markerId);
        return button;
    }

    private void SyncActions(bool canTrack, bool custom)
    {
        TrackRouteButton.IsEnabled = canTrack;
        // 分享码/文件都是从 MapRouteFile 出来的，内置路线没有这份数据。
        CopyCodeButton.IsEnabled = custom && canTrack;
        ExportButton.IsEnabled = custom && canTrack;
        EditRouteButton.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        RenameButton.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        DeleteRouteButton.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
    }

    // ===== 编辑区 =====

    private void SyncStops()
    {
        StopList.Children.Clear();
        for (var i = 0; i < _stops.Count; i++)
        {
            StopList.Children.Add(BuildStopRow(i));
        }

        CountText.Text = UiText.RouteCount(_stops.Count);
        EmptyText.Visibility = _stops.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AddButton.IsEnabled = _candidateId is not null;
        AddButton.ToolTip = _candidateId is null ? UiText.RouteAddHint : null;
        ClearButton.IsEnabled = _stops.Count > 0;
        SaveButton.IsEnabled = _stops.Count > 0;
    }

    private Border BuildStopRow(int index)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var label = new TextBlock
        {
            Text = UiText.RouteStopLine(index + 1, _stops[index].Name),
            Style = StyleOf("FieldLabel"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 2, 6, 2),
        };
        Grid.SetColumn(label, 0);
        grid.Children.Add(label);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        buttons.Children.Add(StopButton(
            UiText.RouteStopUp, UiText.RouteStopMoveName(index + 1, UiText.RouteStopUp), index > 0, () => Move(index, -1)));
        buttons.Children.Add(StopButton(
            UiText.RouteStopDown, UiText.RouteStopMoveName(index + 1, UiText.RouteStopDown), index < _stops.Count - 1, () => Move(index, 1)));
        buttons.Children.Add(StopButton(
            UiText.RouteStopRemove, UiText.RouteStopMoveName(index + 1, UiText.RouteStopRemove), true, () => RemoveAt(index)));
        Grid.SetColumn(buttons, 1);
        grid.Children.Add(buttons);

        return new Border
        {
            Style = StyleOf("RecessPanel"),
            Padding = new Thickness(8, 4, 6, 4),
            Margin = new Thickness(0, 0, 0, 4),
            Child = grid,
        };
    }

    private Button StopButton(string text, string automationName, bool enabled, Action action)
    {
        var button = new Button
        {
            Content = text,
            Style = StyleOf("GhostButton"),
            FontSize = 11,
            Height = 24,
            Padding = new Thickness(6, 0, 6, 0),
            Margin = new Thickness(2, 0, 0, 0),
            IsEnabled = enabled,
        };
        AutomationProperties.SetName(button, automationName);
        button.Click += (_, _) => action();
        return button;
    }

    private void Move(int index, int delta)
    {
        var target = index + delta;
        if (index < 0 || index >= _stops.Count || target < 0 || target >= _stops.Count)
        {
            return;
        }

        (_stops[index], _stops[target]) = (_stops[target], _stops[index]);
        StatusText.Text = string.Empty;
        SyncStops();
    }

    private void RemoveAt(int index)
    {
        if (index < 0 || index >= _stops.Count)
        {
            return;
        }

        _stops.RemoveAt(index);
        StatusText.Text = string.Empty;
        SyncStops();
    }

    // ===== 选中 =====

    private void SelectBuiltin(MapBuiltinRoute route)
    {
        if (_editing)
        {
            ShowStatus(UiText.RouteEditBusy);
            return;
        }

        _selectedBuiltin = route;
        _selectedCustomIndex = -1;
        RaiseHighlight(route.MarkersOf(_mapId));
        ShowStatus(UiText.RouteOpened(route.Name));
        Rebuild();
    }

    private void SelectCustom(int index)
    {
        if (_editing)
        {
            ShowStatus(UiText.RouteEditBusy);
            return;
        }

        if (index < 0 || index >= _custom.Count)
        {
            return;
        }

        _selectedBuiltin = null;
        _selectedCustomIndex = index;
        RaiseHighlight(MarkerIdsOf(_custom[index]));
        ShowStatus(UiText.RouteOpened(_custom[index].Name));
        Rebuild();
    }

    private void BeginEdit(int index)
    {
        _editing = true;
        _editingIndex = index >= 0 && index < _custom.Count ? index : -1;
        _selectedBuiltin = null;
        _stops.Clear();

        if (_editingIndex >= 0)
        {
            var route = _custom[_editingIndex];
            _stops.AddRange(route.Stops);
            NameBox.Text = route.Name;
            _selectedCustomIndex = _editingIndex;
            RaiseHighlight(MarkerIdsOf(route));
        }
        else
        {
            NameBox.Text = MapRouteFile.DefaultName;
            _selectedCustomIndex = -1;
            RaiseHighlight(null);
        }

        ShowStatus(UiText.RouteEditHint);
        Rebuild();
        NameBox.Focus();
        NameBox.SelectAll();
    }

    // ===== 事件 =====

    private void OnNewClicked(object sender, RoutedEventArgs e)
    {
        if (_editing)
        {
            ShowStatus(UiText.RouteEditBusy);
            return;
        }

        BeginEdit(-1);
    }

    private void OnEditClicked(object sender, RoutedEventArgs e)
    {
        if (_editing)
        {
            ShowStatus(UiText.RouteEditBusy);
            return;
        }

        if (_selectedCustomIndex < 0)
        {
            ShowStatus(UiText.RouteNoSelection);
            return;
        }

        BeginEdit(_selectedCustomIndex);
    }

    /// <summary>重命名就是「进编辑态并把名字框整段选上」，改完点保存才落盘。</summary>
    private void OnRenameClicked(object sender, RoutedEventArgs e) => OnEditClicked(sender, e);

    private void OnCancelClicked(object sender, RoutedEventArgs e)
    {
        _editing = false;
        _editingIndex = -1;
        _stops.Clear();
        NameBox.Text = MapRouteFile.DefaultName;
        ShowStatus(UiText.RouteEditCancelled);
        Rebuild();
    }

    private void OnSaveClicked(object sender, RoutedEventArgs e)
    {
        if (!_editing)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_mapId))
        {
            ShowStatus(UiText.RouteNeedMap);
            return;
        }

        var name = NameBox.Text?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            ShowStatus(UiText.RouteNeedName);
            return;
        }

        if (!MapRouteFile.TryCreate(name, _mapId, _stops, out var route, out var reason) || route is null)
        {
            ShowStatus(reason);
            return;
        }

        if (_editingIndex >= 0 && _editingIndex < _custom.Count)
        {
            _custom[_editingIndex] = route;
            _selectedCustomIndex = _editingIndex;
        }
        else
        {
            _custom.Add(route);
            _selectedCustomIndex = _custom.Count - 1;
        }

        _editing = false;
        _editingIndex = -1;
        _selectedBuiltin = null;

        var saved = TrySaveCustomStore(out var saveReason);
        ShowStatus(saved
            ? UiText.RouteSavedCustom(route.Name, route.Stops.Count)
            : UiText.RouteStoreSaveFailed(saveReason));
        RaiseHighlight(MarkerIdsOf(route));
        Rebuild();
    }

    private void OnDeleteClicked(object sender, RoutedEventArgs e)
    {
        if (_selectedCustomIndex < 0 || _selectedCustomIndex >= _custom.Count)
        {
            ShowStatus(UiText.RouteNoSelection);
            return;
        }

        DeleteCustom(_selectedCustomIndex);
    }

    private void DeleteCustom(int index)
    {
        if (_editing)
        {
            ShowStatus(UiText.RouteEditBusy);
            return;
        }

        if (index < 0 || index >= _custom.Count)
        {
            return;
        }

        var route = _custom[index];
        if (!ConfirmDelete(route.Name))
        {
            return;
        }

        _custom.RemoveAt(index);
        if (_selectedCustomIndex == index)
        {
            _selectedCustomIndex = -1;
            RaiseHighlight(null);
        }
        else if (_selectedCustomIndex > index)
        {
            _selectedCustomIndex--;
        }

        if (_editingIndex == index)
        {
            _editing = false;
            _editingIndex = -1;
            _stops.Clear();
        }
        else if (_editingIndex > index)
        {
            _editingIndex--;
        }

        // 先改内存再落盘：落盘失败只提示原因，界面上的删除照旧生效，不然删了又跳回来更费解。
        ShowStatus(TrySaveCustomStore(out var saveReason)
            ? UiText.RouteDeleted(route.Name)
            : UiText.RouteStoreSaveFailed(saveReason));
        Rebuild();
    }

    private bool ConfirmDelete(string name)
    {
        var owner = Window.GetWindow(this);
        var answer = owner is null
            ? MessageBox.Show(
                UiText.RouteDeleteConfirm(name), UiText.RouteDeleteConfirmTitle,
                MessageBoxButton.YesNo, MessageBoxImage.Question)
            : MessageBox.Show(
                owner, UiText.RouteDeleteConfirm(name), UiText.RouteDeleteConfirmTitle,
                MessageBoxButton.YesNo, MessageBoxImage.Question);
        return answer == MessageBoxResult.Yes;
    }

    private void OnAddClicked(object sender, RoutedEventArgs e)
    {
        if (!_editing)
        {
            return;
        }

        if (_candidateId is null)
        {
            ShowStatus(UiText.RouteAddHint);
            return;
        }

        _stops.Add(new MapRouteStop(_candidateId, _candidateName, _candidateX, _candidateZ));
        ShowStatus(UiText.RouteAdded(_candidateName));
        SyncStops();
    }

    private void OnClearClicked(object sender, RoutedEventArgs e)
    {
        _stops.Clear();
        CodeBox.Text = string.Empty;
        ShowStatus(UiText.RouteCleared);
        SyncStops();
    }

    private void OnTrackClicked(object sender, RoutedEventArgs e)
    {
        var stops = CurrentTrackStops(out var reason);
        if (stops is null || stops.Count == 0)
        {
            ShowStatus(reason.Length > 0 ? reason : UiText.RouteNeedStops);
            return;
        }

        TrackRequested?.Invoke(this, stops);
    }

    private IReadOnlyList<MapRouteStop>? CurrentTrackStops(out string reason)
    {
        reason = string.Empty;

        if (_selectedBuiltin is { } builtin)
        {
            return BuiltinStops(builtin, out reason);
        }

        if (SelectedCustom is { } route)
        {
            return route.Stops;
        }

        if (_stops.Count > 0)
        {
            return _stops.ToArray();
        }

        reason = UiText.RouteNeedStops;
        return null;
    }

    /// <summary>内置路线只有点位 id：靠展示层换成名字与世界坐标；缺坐标的站点跳过并报数。</summary>
    private IReadOnlyList<MapRouteStop>? BuiltinStops(MapBuiltinRoute route, out string reason)
    {
        reason = string.Empty;
        var stops = new List<MapRouteStop>();
        var missing = 0;

        foreach (var id in OrderedMarkerIds(route, _mapId))
        {
            var marker = _layer?.FindMarker(id);
            if (marker is null)
            {
                missing++;
                continue;
            }

            stops.Add(new MapRouteStop(marker.Id, marker.Name, marker.WorldX, marker.WorldZ));
        }

        if (missing > 0)
        {
            ShowStatus(UiText.RouteStopsMissing(missing));
        }

        if (stops.Count == 0)
        {
            reason = UiText.RouteNoMarkersHere(route.Name);
            return null;
        }

        return stops;
    }

    private void OnCopyCodeClicked(object sender, RoutedEventArgs e)
    {
        if (!TryCurrentShareRoute(out var route, out var reason) || route is null)
        {
            ShowStatus(reason);
            return;
        }

        var code = route.ToShareCode();
        CodeBox.Text = code;
        try
        {
            Clipboard.SetText(code);
            ShowStatus(UiText.RouteCodeCopied);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            ShowStatus(UiText.RouteClipboardBusy);
        }
    }

    private void OnExportClicked(object sender, RoutedEventArgs e)
    {
        if (!TryCurrentShareRoute(out var route, out var reason) || route is null)
        {
            ShowStatus(reason);
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = UiText.RouteExportTitle,
            Filter = UiText.RouteFileFilter,
            FileName = SafeFileName(route.Name) + ".json",
            DefaultExt = ".json",
            AddExtension = true,
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        ShowStatus(route.TrySaveFile(dialog.FileName, out var saveReason)
            ? UiText.RouteSaved(dialog.FileName)
            : saveReason);
    }

    private void OnImportClicked(object sender, RoutedEventArgs e)
    {
        if (_editing)
        {
            ShowStatus(UiText.RouteEditBusy);
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = UiText.RouteImportTitle,
            Filter = UiText.RouteFileFilter,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        if (!MapRouteFile.TryLoadFile(dialog.FileName, out var route, out var reason) || route is null)
        {
            ShowStatus(reason);
            return;
        }

        AdoptImported(route);
    }

    private void OnPasteCodeClicked(object sender, RoutedEventArgs e)
    {
        if (_editing)
        {
            ShowStatus(UiText.RouteEditBusy);
            return;
        }

        if (!MapRouteFile.TryDecodeShareCode(CodeBox.Text, out var route, out var reason) || route is null)
        {
            ShowStatus(reason);
            return;
        }

        AdoptImported(route);
    }

    /// <summary>导入进来的路线直接进「我的路线」并落盘：与参考软件「导入即得一条可追踪路线」一致。</summary>
    private void AdoptImported(MapRouteFile route)
    {
        _custom.Add(route);
        var index = _custom.Count - 1;
        var saved = TrySaveCustomStore(out var saveReason);

        if (!string.Equals(route.MapId, _mapId, StringComparison.Ordinal))
        {
            // 别的图的路线照存，只是当前这张图看不到，提示清楚免得用户以为导入失败。
            _selectedBuiltin = null;
            _selectedCustomIndex = -1;
            ShowStatus(saved
                ? UiText.RouteImportedElsewhere(route.Name, route.MapId)
                : UiText.RouteStoreSaveFailed(saveReason));
            Rebuild();
            return;
        }

        _selectedBuiltin = null;
        _selectedCustomIndex = index;
        ShowStatus(saved
            ? UiText.RouteLoaded(route.Name, route.Stops.Count)
            : UiText.RouteStoreSaveFailed(saveReason));
        RaiseHighlight(MarkerIdsOf(route));
        Rebuild();
    }

    // ===== 自定义路线库 =====

    private void LoadCustomRoutes()
    {
        if (_customLoaded)
        {
            return;
        }

        _customLoaded = true;
        _custom.Clear();

        string text;
        try
        {
            if (!File.Exists(CustomStorePath))
            {
                return;
            }

            text = File.ReadAllText(CustomStorePath, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ShowStatus(UiText.RouteStoreLoadFailed(UiText.RouteStoreUnreadable));
            return;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            ShowStatus(UiText.RouteStoreLoadFailed(UiText.RouteStoreBroken));
            return;
        }

        if (node is not JsonObject root || root["routes"] is not JsonArray list)
        {
            ShowStatus(UiText.RouteStoreLoadFailed(UiText.RouteStoreBroken));
            return;
        }

        var broken = 0;
        foreach (var item in list)
        {
            // 逐条解析：坏的那条跳过，别让一条脏数据把整库都判死。
            if (item is not JsonObject ||
                !MapRouteFile.TryParseJson(item.ToJsonString(), out var route, out _) ||
                route is null)
            {
                broken++;
                continue;
            }

            _custom.Add(route);
        }

        if (broken > 0)
        {
            ShowStatus(UiText.RouteStorePartial(broken));
        }
    }

    private bool TrySaveCustomStore(out string reason)
    {
        reason = string.Empty;
        try
        {
            var list = new JsonArray();
            foreach (var route in _custom)
            {
                if (JsonNode.Parse(route.ToJson()) is { } node)
                {
                    list.Add(node);
                }
            }

            var root = new JsonObject
            {
                ["schema"] = CustomStoreSchema,
                ["routes"] = list,
            };

            var directory = Path.GetDirectoryName(CustomStorePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(CustomStorePath, root.ToJsonString(StoreJson), new UTF8Encoding(false));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or JsonException)
        {
            reason = UiText.RouteStoreWriteFailed;
            return false;
        }
    }

    // ===== 小工具 =====

    private Style StyleOf(string key) => (Style)FindResource(key);

    private void RaiseLocate(string markerId)
    {
        if (LocateRequested is null)
        {
            ShowStatus(UiText.RouteLocateMissing);
            return;
        }

        LocateRequested.Invoke(this, markerId);
    }

    /// <summary>让地图页高亮这条路线在当前图的全部点位；null 表示取消高亮。</summary>
    private void RaiseHighlight(IReadOnlyList<string>? markers) => HighlightRequested?.Invoke(this, markers!);

    private static void ShowOptionalText(TextBlock block, string? text)
    {
        block.Text = text ?? string.Empty;
        block.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>这条路线的点数：优先用 counts，缺了退回 markers 条数。</summary>
    private static int MapCount(MapBuiltinRoute route, string mapId) =>
        route.Counts.TryGetValue(mapId, out var count) ? count : route.MarkersOf(mapId).Count;

    /// <summary>追踪顺序：先按分段顺序拼（段内保持 order），再把没进分段、不在这张图里的点位补齐。</summary>
    private static List<string> OrderedMarkerIds(MapBuiltinRoute route, string mapId)
    {
        var markers = route.MarkersOf(mapId);
        var known = new HashSet<string>(markers, StringComparer.Ordinal);
        var added = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<string>(markers.Count);

        foreach (var seg in route.SegsOf(mapId))
        {
            foreach (var id in seg.Order)
            {
                // 段里出现 markers 之外的 id 是脏数据，跳过。
                if (!known.Contains(id) || !added.Add(id))
                {
                    continue;
                }

                ordered.Add(id);
            }
        }

        foreach (var id in markers)
        {
            if (added.Add(id))
            {
                ordered.Add(id);
            }
        }

        return ordered;
    }

    private static IReadOnlyList<string> MarkerIdsOf(MapRouteFile route)
    {
        var ids = new List<string>(route.Stops.Count);
        foreach (var stop in route.Stops)
        {
            if (!string.IsNullOrEmpty(stop.MarkerId))
            {
                ids.Add(stop.MarkerId);
            }
        }

        return ids;
    }

    /// <summary>分享码/导出都只对自定义路线有意义：选中了就用它，否则用编辑缓冲现攒一条。</summary>
    private bool TryCurrentShareRoute(out MapRouteFile? route, out string reason)
    {
        if (SelectedCustom is { } custom)
        {
            route = custom;
            reason = string.Empty;
            return true;
        }

        return MapRouteFile.TryCreate(RouteName, _mapId, _stops, out route, out reason);
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            builder.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
        }

        return builder.Length == 0
            ? MapRouteFile.DefaultName
            : builder.ToString();
    }
}
