using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using XingYuan.App.Maps;
using XingYuan.Core.Maps;
using Path = System.IO.Path;

namespace XingYuan.App.Pages;

/// <summary>
/// 地图页的图例与浮层交互（对齐参考软件「星原地图助手」）：
/// 分类/子分类/细项三态勾选、默认/全选/清空、隐藏已探索、已探索标记、图标大小档、
/// 提示条不透明度、侧栏折叠、点位浮窗贴点位摆位、左下悬停提示条。
/// 数据一律来自 MapPage 已加载的 <c>_display</c>，这里不碰地图文件格式。
/// </summary>
public partial class MapPage
{
    /// <summary>已探索标记存放目录（LocalAppData\XingYuan\map-collected），一张图一个文件。</summary>
    private const string CollectedFolder = "map-collected";

    /// <summary>被取消勾选的一级分类 id：新出现的分类默认可见。</summary>
    private readonly HashSet<int> _hiddenCategories = new();

    /// <summary>被取消勾选的子分类，键是「一级:子级」；细项是「一级:子级:细项」，避免跨分类 id 撞车。</summary>
    private readonly HashSet<string> _hiddenSubs = new(StringComparer.Ordinal);

    /// <summary>被取消勾选的细项（第三级分类）。</summary>
    private readonly HashSet<string> _hiddenItems = new(StringComparer.Ordinal);

    /// <summary>展开着的分类（显示子分类）与子分类（显示细项）。</summary>
    private readonly HashSet<int> _expandedCategories = new();
    private readonly HashSet<string> _expandedSubs = new(StringComparer.Ordinal);

    /// <summary>已标记「已探索」的点位 id（当前这张图）。</summary>
    private readonly HashSet<string> _collected = new(StringComparer.Ordinal);

    private string _collectedMapId = string.Empty;
    private LocalSettings? _ownSettings;
    private bool _hideCollected;
    private int _iconSizeLevel = 1;
    private double _tipOpacity = 1;
    private bool _sideCollapsed;
    private bool _routeTab;
    private bool _applyingPrefs;

    /// <summary>页面偏好统一走主窗口那份设置实例，避免两个实例互相覆盖。</summary>
    private LocalSettings Settings => _host?.Settings ?? (_ownSettings ??= LocalSettings.Load());

    /// <summary>隐藏了几类（一级 + 子级都算），列表空态提示据此区分「没匹配」和「全被你藏了」。</summary>
    private int HiddenCategoryCount => _hiddenCategories.Count + _hiddenSubs.Count + _hiddenItems.Count;

    /// <summary>构造时调一次：套用上次的偏好，并把画布/搜索框/尺寸变化接上。</summary>
    private void InitializeLegend()
    {
        MapCanvas.MarkerHovered += OnCanvasMarkerHovered;
        MapCanvas.BackgroundClicked += OnCanvasBackgroundClicked;
        MapCanvas.ViewChanged += (_, _) => PositionDock();
        MapCanvas.SizeChanged += (_, _) => PositionDock();
        SearchBox.PreviewKeyDown += OnSearchKeyDown;
        ApplyMapPrefs();
    }

    /// <summary>把设置里的地图偏好读回字段，再刷一遍界面。</summary>
    private void ApplyMapPrefs()
    {
        _applyingPrefs = true;
        try
        {
            var settings = Settings;
            _hiddenCategories.Clear();
            foreach (var id in settings.MapHiddenCategories) _hiddenCategories.Add(id);
            _hiddenSubs.Clear();
            foreach (var key in settings.MapHiddenSubCategories) _hiddenSubs.Add(key);
            _hiddenItems.Clear();
            foreach (var key in settings.MapHiddenItems) _hiddenItems.Add(key);
            _expandedCategories.Clear();
            foreach (var id in settings.MapExpandedCategories) _expandedCategories.Add(id);
            _expandedSubs.Clear();
            foreach (var key in settings.MapExpandedSubs) _expandedSubs.Add(key);

            _hideCollected = settings.MapHideCollected;
            _iconSizeLevel = Math.Clamp(settings.MapIconSize, 0, 2);
            _tipOpacity = Math.Clamp(settings.MapTipOpacity, 0.35, 1);
            _sideCollapsed = settings.MapSideCollapsed;
            _routeTab = settings.MapRouteTab;

            ApplyLegendUi();
            ApplyCanvasPrefs();
        }
        finally
        {
            _applyingPrefs = false;
        }
    }

    /// <summary>固定的文案与勾选态：XAML 只留空串，中文全在 UiText 里。</summary>
    private void ApplyLegendUi()
    {
        TabLegend.Content = UiText.MapTabLegend;
        TabRoute.Content = UiText.MapTabRoute;
        FilterDefaultButton.Content = UiText.MapFilterDefault;
        FilterAllButton.Content = UiText.MapFilterAll;
        FilterClearButton.Content = UiText.MapFilterClear;
        HideCollectedToggle.Content = UiText.MapHideCollected;
        DeckLabelText.Text = UiText.MapDeckLabel;
        QuickButton.ToolTip = UiText.MapQuickTitle;
        QuickPanelTitle.Text = UiText.MapQuickTitle;
        QuickIconSizeLabel.Text = UiText.MapQuickIconSize;
        QuickTipOpacityLabel.Text = UiText.MapQuickTipOpacity;
        IconSmallButton.Content = UiText.MapIconSizeSmall;
        IconMediumButton.Content = UiText.MapIconSizeMedium;
        IconLargeButton.Content = UiText.MapIconSizeLarge;
        LocCenterButton.Content = UiText.MapCenterHere;
        DockCloseButton.ToolTip = UiText.MapDockClose;
        ReasonTitleText.Text = UiText.MapReasonTitle;

        HideCollectedToggle.IsChecked = _hideCollected;
        IconSmallButton.IsChecked = _iconSizeLevel == 0;
        IconMediumButton.IsChecked = _iconSizeLevel == 1;
        IconLargeButton.IsChecked = _iconSizeLevel == 2;
        TipOpacitySlider.Value = _tipOpacity;
        LocTipBar.Opacity = _tipOpacity;

        SidePanel.Visibility = _sideCollapsed ? Visibility.Collapsed : Visibility.Visible;
        SideToggle.Content = _sideCollapsed ? "›" : "‹";
        SideToggle.ToolTip = _sideCollapsed ? UiText.MapSideExpand : UiText.MapSideCollapse;

        TabLegend.IsChecked = !_routeTab;
        TabRoute.IsChecked = _routeTab;
        LegendPane.Visibility = _routeTab ? Visibility.Collapsed : Visibility.Visible;
        RoutePane.Visibility = _routeTab ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>把偏好推给画布；换图时顺手把这张图的已探索标记读回来。</summary>
    private void ApplyCanvasPrefs()
    {
        if (!string.Equals(_collectedMapId, _mapId, StringComparison.Ordinal)) LoadCollected(_mapId);
        MapCanvas.SetCollected(_collected, _hideCollected);
        MapCanvas.IconSizeLevel = _iconSizeLevel;
        RefreshLocBadge();
    }

    private void SaveMapPrefs()
    {
        if (_applyingPrefs) return;
        var settings = Settings;
        settings.MapHiddenCategories = _hiddenCategories.ToList();
        settings.MapHiddenSubCategories = _hiddenSubs.ToList();
        settings.MapHiddenItems = _hiddenItems.ToList();
        settings.MapExpandedCategories = _expandedCategories.ToList();
        settings.MapExpandedSubs = _expandedSubs.ToList();
        settings.MapHideCollected = _hideCollected;
        settings.MapIconSize = _iconSizeLevel;
        settings.MapTipOpacity = _tipOpacity;
        settings.MapSideCollapsed = _sideCollapsed;
        settings.MapRouteTab = _routeTab;
        settings.Save();
    }

    // ===== 分类树（对齐参考软件的三态勾选；分类 → 子分类 → 细项三级）=====

    /// <summary>建树：一级分类一行，展开后缩进列出子分类，子分类展开再列出细项，各自带点位数。</summary>
    private void BuildCategoryTree(MapDisplayLayer layer)
    {
        _buildingChips = true;
        try
        {
            var topCounts = layer.CountByCategory();
            var subCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var itemCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var marker in layer.Markers)
            {
                var key = SubKey(marker.Category, marker.Sub);
                subCounts[key] = subCounts.TryGetValue(key, out var count) ? count + 1 : 1;
                if (marker.Item <= 0) continue;
                // 细项只有生活采集那一支带，计数单独攒：没有点位的细项不往树里画
                var itemKey = ItemKey(marker.Category, marker.Sub, marker.Item);
                itemCounts[itemKey] = itemCounts.TryGetValue(itemKey, out var itemCount) ? itemCount + 1 : 1;
            }

            foreach (var category in layer.Categories)
            {
                if (!topCounts.TryGetValue(category.Id, out var total) || total <= 0) continue;
                CategoryPanel.Children.Add(BuildCategoryNode(category, total, subCounts, itemCounts));
            }
        }
        finally
        {
            _buildingChips = false;
        }
    }

    /// <summary>展开箭头：只切展开不切显隐，跟参考软件一样「箭头管展开、行名管勾选」。</summary>
    private Button BuildExpander(bool expanded, Action onToggled)
    {
        var arrow = new Button
        {
            Style = (Style)FindResource("LinkButton"),
            Content = expanded ? "▾" : "▸",
            Width = 16,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 2, 0),
            Focusable = false,
            IsTabStop = false,
        };
        arrow.Click += (_, _) => onToggled();
        return arrow;
    }

    /// <summary>一个一级分类节点：展开箭头 + 三态勾选 + 名称计数，展开时下面挂子分类与细项。</summary>
    private UIElement BuildCategoryNode(
        MapDisplayCategory category, int total,
        IReadOnlyDictionary<string, int> subCounts, IReadOnlyDictionary<string, int> itemCounts)
    {
        var block = new StackPanel { Margin = new Thickness(0, 0, 0, 2) };
        var expanded = _expandedCategories.Contains(category.Id);
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(category.Subs.Count > 0
            ? BuildExpander(expanded, () =>
            {
                if (!_expandedCategories.Add(category.Id)) _expandedCategories.Remove(category.Id);
                SaveMapPrefs();
                BuildCategoryPanel();
            })
            : new Border { Width = 16 });

        // 三态只当显示用（全勾/半勾/全不勾），点击后的状态由模型裁决：
        // 交给 IsThreeState 自己循环会出现「半勾点不回全勾」的死角。
        var check = new CheckBox
        {
            Style = (Style)FindResource("MapTreeCheck"),
            Content = UiText.MapCategoryNode(category.Name, total),
            IsThreeState = false,
            IsChecked = CategoryState(category),
        };
        check.Click += (_, _) =>
        {
            if (_buildingChips) return;
            SetCategoriesHidden(category, CategoryState(category) == true);
        };
        header.Children.Add(check);
        block.Children.Add(header);

        if (!expanded) return block;
        foreach (var sub in category.Subs)
        {
            var key = SubKey(category.Id, sub.Id);
            if (!subCounts.TryGetValue(key, out var count)) continue;
            block.Children.Add(BuildSubNode(category, sub, key, count, itemCounts));
        }

        return block;
    }

    /// <summary>子分类节点：同样「箭头管展开、行名管勾选」，展开后列出细项。</summary>
    private UIElement BuildSubNode(
        MapDisplayCategory category, MapDisplayCategory sub, string key, int count,
        IReadOnlyDictionary<string, int> itemCounts)
    {
        var block = new StackPanel { Margin = new Thickness(22, 4, 0, 0) };
        var expanded = _expandedSubs.Contains(key);
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(sub.Items.Count > 0
            ? BuildExpander(expanded, () =>
            {
                if (!_expandedSubs.Add(key)) _expandedSubs.Remove(key);
                SaveMapPrefs();
                BuildCategoryPanel();
            })
            : new Border { Width = 16 });

        var check = new CheckBox
        {
            Style = (Style)FindResource("MapTreeCheck"),
            Content = UiText.MapCategoryNode(sub.Name, count),
            IsThreeState = false,
            IsChecked = SubState(category, sub),
        };
        check.Click += (_, _) =>
        {
            if (_buildingChips) return;
            SetSubHidden(category, sub, SubState(category, sub) == true);
        };
        header.Children.Add(check);
        block.Children.Add(header);

        if (!expanded) return block;
        foreach (var item in sub.Items)
        {
            var itemKey = ItemKey(category.Id, sub.Id, item.Id);
            if (!itemCounts.TryGetValue(itemKey, out var itemCount)) continue;
            var itemCheck = new CheckBox
            {
                Style = (Style)FindResource("MapTreeCheck"),
                Content = UiText.MapCategoryNode(item.Name, itemCount),
                IsChecked = SubState(category, sub) != false && !_hiddenItems.Contains(itemKey),
                Margin = new Thickness(22, 4, 0, 0),
            };
            itemCheck.Click += (_, _) =>
            {
                if (_buildingChips) return;
                if (itemCheck.IsChecked == true) _hiddenItems.Remove(itemKey);
                else _hiddenItems.Add(itemKey);
                SyncParentHidden(category);
                AfterFilterChanged();
            };
            block.Children.Add(itemCheck);
        }

        return block;
    }

    /// <summary>一级行三态：全勾 = 勾，全不勾 = 不勾，中间 = 半勾。</summary>
    private bool? CategoryState(MapDisplayCategory category)
    {
        if (_hiddenCategories.Contains(category.Id)) return false;
        if (category.Subs.Count == 0) return true;
        var states = category.Subs.Select(sub => SubState(category, sub)).ToList();
        if (states.All(state => state == true)) return true;
        return states.All(state => state == false) ? false : null;
    }

    /// <summary>子分类行三态：自己被藏或细项全藏 = 不勾；细项全勾 = 勾；中间 = 半勾。</summary>
    private bool? SubState(MapDisplayCategory category, MapDisplayCategory sub)
    {
        if (_hiddenCategories.Contains(category.Id) || _hiddenSubs.Contains(SubKey(category.Id, sub.Id)))
            return false;
        if (sub.Items.Count == 0) return true;
        var hidden = sub.Items.Count(item =>
            _hiddenItems.Contains(ItemKey(category.Id, sub.Id, item.Id)));
        if (hidden == 0) return true;
        return hidden == sub.Items.Count ? false : null;
    }

    /// <summary>子级全藏就让父级也藏，只要还有一个可见就把父级放开——不然父行状态会骗人。</summary>
    private void SyncParentHidden(MapDisplayCategory category)
    {
        if (category.Subs.Count == 0) return;
        foreach (var sub in category.Subs)
        {
            if (sub.Items.Count == 0) continue;
            var key = SubKey(category.Id, sub.Id);
            var hiddenAll = sub.Items.All(item =>
                _hiddenItems.Contains(ItemKey(category.Id, sub.Id, item.Id)));
            if (hiddenAll) _hiddenSubs.Add(key);
            else _hiddenSubs.Remove(key);
        }

        if (category.Subs.All(sub => _hiddenSubs.Contains(SubKey(category.Id, sub.Id))))
            _hiddenCategories.Add(category.Id);
        else
            _hiddenCategories.Remove(category.Id);
    }

    /// <summary>整类藏/显示：父行连同它的子行、细项一起改，跟参考软件点父行勾选框一样。</summary>
    private void SetCategoriesHidden(MapDisplayCategory category, bool hide)
    {
        ClearCategoryHidden(category);
        if (hide) _hiddenCategories.Add(category.Id);
        AfterFilterChanged();
    }

    /// <summary>子分类藏/显示：连它的细项一起改，再把父行状态对齐。</summary>
    private void SetSubHidden(MapDisplayCategory category, MapDisplayCategory sub, bool hide)
    {
        ClearSubHidden(category, sub);
        _hiddenCategories.Remove(category.Id);
        if (hide) _hiddenSubs.Add(SubKey(category.Id, sub.Id));
        SyncParentHidden(category);
        AfterFilterChanged();
    }

    private void ClearCategoryHidden(MapDisplayCategory category)
    {
        _hiddenCategories.Remove(category.Id);
        foreach (var sub in category.Subs) ClearSubHidden(category, sub);
    }

    private void ClearSubHidden(MapDisplayCategory category, MapDisplayCategory sub)
    {
        _hiddenSubs.Remove(SubKey(category.Id, sub.Id));
        foreach (var item in sub.Items) _hiddenItems.Remove(ItemKey(category.Id, sub.Id, item.Id));
    }

    /// <summary>分类勾选变了：存偏好、重建树（父行三态要跟着变）、重筛列表与画布。</summary>
    private void AfterFilterChanged()
    {
        SaveMapPrefs();
        BuildCategoryPanel();
        RenderList();
        RenderDetail();
    }

    /// <summary>树里的显隐键：分类用 id，子分类「分类:子分类」、细项「分类:子分类:细项」，避免跨分类撞车。</summary>
    private static string SubKey(int category, int sub) => $"{category}:{sub}";

    private static string ItemKey(int category, int sub, int item) => $"{category}:{sub}:{item}";

    /// <summary>
    /// 左栏内容取舍：搜索时用结果列表顶替分类树（参考软件就是一块区域二选一），
    /// 没有分类可摆时也把树收起来，别留一段空白。
    /// </summary>
    private void ApplyLegendMode()
    {
        var searching = Keyword.Length > 0;
        var tree = _package is not null && !searching && CategoryPanel.Children.Count > 0;
        ResultHost.Visibility = _package is null || searching ? Visibility.Visible : Visibility.Collapsed;
        CategoryScroll.Visibility = tree ? Visibility.Visible : Visibility.Collapsed;
        CategoryLabel.Visibility = tree ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>画布/列表共用：这个点位有没有被分类勾选或「隐藏已探索」滤掉。</summary>
    private bool MarkerVisible(MapDisplayMarker marker)
    {
        if (_hideCollected && _collected.Contains(marker.Id)) return false;
        if (_hiddenCategories.Contains(marker.Category)) return false;
        if (_hiddenSubs.Contains(SubKey(marker.Category, marker.Sub))) return false;
        return marker.Item <= 0 || !_hiddenItems.Contains(ItemKey(marker.Category, marker.Sub, marker.Item));
    }

    /// <summary>列表行口径：没有展示层记录的点位（纯传送锚点）永远算可见。</summary>
    private bool RowVisible(PointRow row) => row.Shown is null || MarkerVisible(row.Shown);

    // ===== 过滤行 / 页签 / 侧栏 =====

    private void OnFilterDefaultClicked(object sender, RoutedEventArgs e)
    {
        _hiddenCategories.Clear();
        _hiddenSubs.Clear();
        _hiddenItems.Clear();
        _hideCollected = false;
        HideCollectedToggle.IsChecked = false;
        ApplyCanvasPrefs();
        AfterFilterChanged();
    }

    private void OnFilterAllClicked(object sender, RoutedEventArgs e)
    {
        _hiddenCategories.Clear();
        _hiddenSubs.Clear();
        _hiddenItems.Clear();
        ApplyCanvasPrefs();
        AfterFilterChanged();
    }

    private void OnFilterClearClicked(object sender, RoutedEventArgs e)
    {
        if (_display is null) return;
        _hiddenCategories.Clear();
        _hiddenSubs.Clear();
        _hiddenItems.Clear();
        foreach (var category in _display.Categories)
        {
            _hiddenCategories.Add(category.Id);
            foreach (var sub in category.Subs)
            {
                _hiddenSubs.Add(SubKey(category.Id, sub.Id));
                foreach (var item in sub.Items) _hiddenItems.Add(ItemKey(category.Id, sub.Id, item.Id));
            }
        }

        AfterFilterChanged();
    }

    private void OnHideCollectedClicked(object sender, RoutedEventArgs e)
    {
        _hideCollected = HideCollectedToggle.IsChecked == true;
        ApplyCanvasPrefs();
        AfterFilterChanged();
    }

    private void OnTabClicked(object sender, RoutedEventArgs e)
    {
        _routeTab = ReferenceEquals(sender, TabRoute);
        TabLegend.IsChecked = !_routeTab;
        TabRoute.IsChecked = _routeTab;
        LegendPane.Visibility = _routeTab ? Visibility.Collapsed : Visibility.Visible;
        RoutePane.Visibility = _routeTab ? Visibility.Visible : Visibility.Collapsed;
        SaveMapPrefs();
    }

    private void OnSideToggleClicked(object sender, RoutedEventArgs e)
    {
        _sideCollapsed = !_sideCollapsed;
        SidePanel.Visibility = _sideCollapsed ? Visibility.Collapsed : Visibility.Visible;
        SideToggle.Content = _sideCollapsed ? "›" : "‹";
        SideToggle.ToolTip = _sideCollapsed ? UiText.MapSideExpand : UiText.MapSideCollapse;
        SaveMapPrefs();
        PositionDock();
    }

    // ===== 右下快捷设置 =====

    private void OnQuickClicked(object sender, RoutedEventArgs e) =>
        QuickPanel.Visibility = QuickPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;


    private void OnIconSizeClicked(object sender, RoutedEventArgs e)
    {
        _iconSizeLevel = ReferenceEquals(sender, IconSmallButton) ? 0
            : ReferenceEquals(sender, IconLargeButton) ? 2
            : 1;
        IconSmallButton.IsChecked = _iconSizeLevel == 0;
        IconMediumButton.IsChecked = _iconSizeLevel == 1;
        IconLargeButton.IsChecked = _iconSizeLevel == 2;
        MapCanvas.IconSizeLevel = _iconSizeLevel;
        SaveMapPrefs();
    }

    private void OnTipOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _tipOpacity = Math.Clamp(e.NewValue, 0.35, 1);
        LocTipBar.Opacity = _tipOpacity;
        SaveMapPrefs();
    }

    // ===== 悬停提示条 / 点位浮窗 =====

    /// <summary>指针划过点位：贴指针摆一条小胶囊（名称 + 分类路径 + 坐标），离开就收。</summary>
    private void OnCanvasMarkerHovered(object? sender, MapHoverEventArgs e)
    {
        if (e.Marker is not { } marker || _display is null)
        {
            LocTipBar.Visibility = Visibility.Collapsed;
            return;
        }

        TipTitleText.Text = string.IsNullOrWhiteSpace(marker.Name) ? marker.Id : marker.Name;
        TipText.Text = UiText.MapHoverDetail(
            _display.CategoryPath(marker),
            $"东 {marker.WorldX:0.#} · 北 {marker.WorldZ:0.#}");
        LocTipBar.Visibility = Visibility.Visible;
        LocTipBar.Opacity = _tipOpacity;

        // 先量出自然尺寸再夹在视口里：右边放不下就翻到指针左侧，下边放不下就翻上去。
        LocTipBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = LocTipBar.DesiredSize;
        var x = e.Screen.X + 14;
        var y = e.Screen.Y + 14;
        if (x + size.Width > MapCanvas.ActualWidth - 8) x = e.Screen.X - size.Width - 14;
        if (y + size.Height > MapCanvas.ActualHeight - 8) y = e.Screen.Y - size.Height - 14;
        Canvas.SetLeft(LocTipBar, Math.Max(4, x));
        Canvas.SetTop(LocTipBar, Math.Max(4, y));
    }

    /// <summary>点图上空白处：跟参考软件一样收起点位浮窗。</summary>
    private void OnCanvasBackgroundClicked(object? sender, EventArgs e) => SelectPoint(null, false);

    private void OnDockCloseClicked(object sender, RoutedEventArgs e) => SelectPoint(null, false);

    /// <summary>
    /// 浮窗贴点位摆：优先右上，右边放不下翻到左侧，上下夹在视口内；
    /// 左侧栏没折叠时最小 x 让开侧栏，别把浮窗压在图例底下。
    /// </summary>
    private void PositionDock()
    {
        if (DockBox.Visibility != Visibility.Visible) return;
        var width = MapCanvas.ActualWidth;
        var height = MapCanvas.ActualHeight;
        if (width <= 0 || height <= 0) return;

        DockBox.Measure(new Size(DockBox.Width, double.PositiveInfinity));
        var size = DockBox.DesiredSize;
        var minX = _sideCollapsed ? 10 : 320;

        double x;
        double y;
        if (_selectedPointId is not null && MapCanvas.ScreenOf(_selectedPointId) is { } anchor)
        {
            x = anchor.X + 18;
            if (x + size.Width > width - 10) x = anchor.X - size.Width - 18;
            y = anchor.Y - (size.Height / 2);
        }
        else
        {
            x = width - size.Width - 12;
            y = 54;
        }

        var maxX = Math.Max(minX, width - size.Width - 10);
        var maxY = Math.Max(54, height - size.Height - 10);
        Canvas.SetLeft(DockBox, Math.Clamp(x, minX, maxX));
        Canvas.SetTop(DockBox, Math.Clamp(y, 54, maxY));
    }

    /// <summary>「已探索」按钮按当前点位是否标记过换文案。</summary>
    private void RefreshExploreButton()
    {
        var marked = _selectedPointId is not null && _collected.Contains(_selectedPointId);
        ExploreButton.Content = marked ? UiText.MapExploreUnmark : UiText.MapExploreMark;
        ExploreButton.Style = (Style)FindResource(marked ? "PrimaryButton" : "GhostButton");
    }

    private void OnExploreClicked(object sender, RoutedEventArgs e)
    {
        if (_selectedPointId is null) return;
        if (!_collected.Remove(_selectedPointId)) _collected.Add(_selectedPointId);
        SaveCollected();
        ApplyCanvasPrefs();
        RefreshExploreButton();
        RenderList();
        RenderDetail();
    }

    /// <summary>右上定位徽标：有没有当前位置。</summary>
    private void RefreshLocBadge()
    {
        var located = _playerWx is not null && _playerWz is not null;
        LocBadgeText.Text = located
            ? $"{UiText.MapLocReady} · 东 {_playerWx:0} 北 {_playerWz:0}"
            : UiText.MapLocMissing;
        LocCenterButton.IsEnabled = located;
    }

    private void OnLocCenterClicked(object sender, RoutedEventArgs e)
    {
        CenterOnPlayer();
    }

    /// <summary>搜索框回车：跳到下一个命中点位并居中，跟参考软件一样不用鼠标来回点。</summary>
    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        var items = PointList.ItemsSource as IList<MapPointItem>;
        if (items is null || items.Count == 0) return;

        var index = _selectedPointId is null
            ? 0
            : items.TakeWhile(i => !string.Equals(i.Id, _selectedPointId, StringComparison.Ordinal)).Count();
        if (index >= items.Count) index = 0;
        SelectPoint(items[index].Id, true);
        e.Handled = true;
    }

    /// <summary>点列表/画布选中的点位，浮窗要摆到它旁边。</summary>
    /// <summary>把视图挪到当前定位（世界米 → 底图像素）；没有定位就什么也不做。</summary>
    private void CenterOnPlayer()
    {
        if (_worldFit is null || _playerWx is not { } wx || _playerWz is not { } wz) return;
        var pixel = _worldFit.ToPixel(wx, wz);
        MapCanvas.CenterOn(pixel.X, pixel.Y);
    }

    // ===== 已探索标记存储 =====

    private static string CollectedPath(string mapId)
    {
        var safe = string.Concat(mapId.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        if (safe.Length == 0) safe = "unknown";
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XingYuan", CollectedFolder);
        return Path.Combine(root, safe + ".json");
    }

    private void LoadCollected(string mapId)
    {
        _collectedMapId = mapId;
        _collected.Clear();
        if (mapId.Length == 0) return;
        try
        {
            var path = CollectedPath(mapId);
            if (!File.Exists(path)) return;
            var ids = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path));
            if (ids is null) return;
            foreach (var id in ids) _collected.Add(id);
        }
        catch (IOException)
        {
            // 读不出来就当没标记过：这只影响绿点显示，不该让整页起不来。
        }
        catch (JsonException)
        {
        }
    }

    private void SaveCollected()
    {
        if (_mapId.Length == 0) return;
        try
        {
            var path = CollectedPath(_mapId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(_collected.OrderBy(i => i, StringComparer.Ordinal)));
        }
        catch (IOException)
        {
        }
    }
}
