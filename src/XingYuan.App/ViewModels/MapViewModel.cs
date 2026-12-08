using System.Collections.ObjectModel;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MapApp;
using XingYuan.App.Infrastructure;
using XingYuan.App.Services;
using XingYuan.Core.Maps;

namespace XingYuan.App.ViewModels;

/// <summary>
/// 只读地图页：地图切换、底图、点位、路线折线、选中路线详情、角色位置与定位状态。
/// 不实现自动跑图、传送、输入；所有坐标都来自定位器推送，没有可信数据时不画任何坐标。
/// </summary>
public sealed partial class MapViewModel : ObservableObject, IDisposable
{
    private readonly LocatorService locator = new();
    private readonly MapRepository repository = new();
    private readonly Dictionary<int, MapCategory> categoryById = new();
    private readonly List<MapRoute> allRoutes = new();

    private bool activated;
    private bool disposed;
    private bool shuttingDown;
    private int loadVersion;
    private string loadedKey = "";

    private MapTabItem? selectedMap;
    private RouteItem? selectedRoute;
    private BitmapImage? mapImage;
    private string routeSearchText = "";
    private string assetError = "";
    private ProjectedMarker[] markers = Array.Empty<ProjectedMarker>();
    private ProjectedLine[] routeLines = Array.Empty<ProjectedLine>();
    private RoutePointItem[] routePins = Array.Empty<RoutePointItem>();

    private bool hasPosition;
    private string playerMapKey = "";
    private double playerNx;
    private double playerNy;
    private double playerFacing;
    private double playerRawX;
    private double playerRawY;
    private string positionText = "等待定位器数据…";
    private string locatorStatus = "定位器未启动";
    private string? locatorError;

    public MapViewModel()
    {
        RestartLocatorCommand = new AsyncRelayCommand(RestartLocatorAsync);
    }

    /// <summary>底图、点位或路线折线变化（静态图层据此重绘）。</summary>
    public event Action? OverlayChanged;

    /// <summary>角色位置变化（玩家图层据此重绘）。</summary>
    public event Action? PlayerChanged;

    public ObservableCollection<MapTabItem> Maps { get; } = new();
    public ObservableCollection<RouteItem> Routes { get; } = new();
    public ObservableCollection<RoutePointItem> RoutePoints { get; } = new();

    public AsyncRelayCommand RestartLocatorCommand { get; }

    // ---------------- 地图 ----------------

    public MapTabItem? SelectedMap
    {
        get => selectedMap;
        set
        {
            if (!Set(ref selectedMap, value)) return;
            OnPropertyChanged(nameof(MapTitleText));
            OnPropertyChanged(nameof(PlayerOnThisMap));
            OnPropertyChanged(nameof(PlayerMapHint));
            RebuildRouteList();
            if (value == null)
            {
                loadedKey = "";
                markers = Array.Empty<ProjectedMarker>();
                MapImage = null;
                RebuildOverlay();
                return;
            }
            int version = ++loadVersion;
            MapImage = null;
            _ = LoadMapImageAsync(value.Info, version);
            _ = LoadMarkersAsync(value.Key, version);
        }
    }

    /// <summary>当前底图；只保留当前一张，切换地图时旧图随引用释放。</summary>
    public BitmapImage? MapImage
    {
        get => mapImage;
        private set { if (Set(ref mapImage, value)) OverlayChanged?.Invoke(); }
    }

    public string MapTitleText => selectedMap == null
        ? "未加载地图"
        : $"{selectedMap.Name} · {markers.Length} 个点位";

    public string MarkerCountText => $"{markers.Length} 个点位";

    public string AssetError
    {
        get => assetError;
        private set { if (Set(ref assetError, value)) OnPropertyChanged(nameof(HasAssetError)); }
    }

    public bool HasAssetError => assetError.Length > 0;

    // ---------------- 路线 ----------------

    public string RouteSearchText
    {
        get => routeSearchText;
        set { if (Set(ref routeSearchText, value)) RebuildRouteList(); }
    }

    public RouteItem? SelectedRoute
    {
        get => selectedRoute;
        set
        {
            if (!Set(ref selectedRoute, value)) return;
            OnPropertyChanged(nameof(HasSelectedRoute));
            OnPropertyChanged(nameof(DetailTitle));
            OnPropertyChanged(nameof(DetailHero));
            RebuildOverlay();
        }
    }

    public bool HasSelectedRoute => selectedRoute != null;

    public string RouteCountText => $"{Routes.Count} 条";

    public string DetailTitle => selectedRoute?.Name ?? "未选择路线";

    public string DetailHero => selectedRoute == null
        ? "在左侧选择一条路线查看点位"
        : $"本图 {selectedRoute.OnMap} 点位 · 共 {selectedRoute.Total} 点位 · {routeLines.Length} 段折线";

    public string DetailStat1K => "本图点位";
    public string DetailStat1V => selectedRoute == null ? "-" : selectedRoute.OnMap.ToString();
    public string DetailStat2K => "折线段";
    public string DetailStat2V => selectedRoute == null ? "-" : routeLines.Length.ToString();
    public string DetailStat3K => "总点位";
    public string DetailStat3V => selectedRoute == null ? "-" : selectedRoute.Total.ToString();

    // ---------------- 叠加层数据（归一化 0–1） ----------------

    public ProjectedMarker[] Markers => markers;
    public ProjectedLine[] RouteLines => routeLines;
    public RoutePointItem[] RoutePins => routePins;

    /// <summary>叠加层数据版本号：图层据此判断要不要重建折线几何缓存。</summary>
    public int OverlayVersion { get; private set; }

    // ---------------- 定位 ----------------

    public bool HasPosition => hasPosition;

    public double PlayerNx => playerNx;
    public double PlayerNy => playerNy;
    public double PlayerFacing => playerFacing;
    public string PlayerMapKey => playerMapKey;

    /// <summary>角色是否就在当前查看的地图上（不在时地图上不画箭头）。</summary>
    public bool PlayerOnThisMap => hasPosition && selectedMap != null && playerMapKey == selectedMap.Key;

    public string PlayerMapHint => !hasPosition || PlayerOnThisMap
        ? ""
        : $"角色位于「{MapNameOf(playerMapKey)}」，当前查看「{selectedMap?.Name ?? "-"}」。";

    public string PositionText => positionText;

    public string LocatorStatusText => locatorStatus;

    public string? LocatorErrorText => locatorError;

    public bool HasLocatorError => locatorError != null;

    public string LocatorChipText => "Locator " + locatorStatus;

    public Brush LocatorDotBrush => locatorError != null ? Red : hasPosition ? Green : Gold;

    // ---------------- 生命周期 ----------------

    /// <summary>首次进入地图页：读取资产（后台）并按需启动定位器。重复调用安全。</summary>
    public async Task ActivateAsync()
    {
        if (activated || disposed || shuttingDown) return;
        activated = true;
        locator.Changed += OnLocatorChanged;

        try
        {
            var data = await Task.Run(LoadRepository);
            if (disposed || shuttingDown) return;
            ApplyRepository(data);
        }
        catch (Exception ex)
        {
            AppLog.Error("map", ex, "读取地图资产失败");
            AssetError = "读取地图资产失败：" + ex.Message;
        }

        if (disposed || shuttingDown) return;
        locator.EnsureStarted();
        RefreshLocatorStatus();
    }

    /// <summary>App 关闭时调用：先标记关闭，再停止定位器与监听，阻止异步续体重新启动。</summary>
    public void Shutdown()
    {
        shuttingDown = true;
        locator.Stop();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        shuttingDown = true;
        locator.Changed -= OnLocatorChanged;
        locator.Dispose();
    }

    private async Task RestartLocatorAsync()
    {
        await locator.RestartAsync();
        RefreshLocatorStatus();
    }

    // ---------------- 资产读取 ----------------

    private sealed record RepositoryData(List<MapInfo> Maps, List<MapRoute> Routes, List<MapCategory> Categories);

    private RepositoryData LoadRepository() => new(
        repository.Maps.ToList(),
        repository.Routes.ToList(),
        repository.Categories.ToList());

    private void ApplyRepository(RepositoryData data)
    {
        categoryById.Clear();
        foreach (var c in data.Categories) categoryById[c.Id] = c;

        allRoutes.Clear();
        allRoutes.AddRange(data.Routes);

        Maps.Clear();
        foreach (var m in data.Maps) Maps.Add(new MapTabItem(m));

        if (repository.LoadError is { } err) AssetError = err;
        else if (Maps.Count == 0) AssetError = "没有可用的地图资产（maps\\meta.json 为空或路径非法）";

        SelectedMap = Maps.Count > 0 ? Maps[0] : null;
        RebuildRouteList();
    }

    private async Task LoadMapImageAsync(MapInfo info, int version)
    {
        BitmapImage? bmp = await Task.Run(() => DecodeMapImage(info));
        if (disposed || shuttingDown || version != loadVersion) return;
        MapImage = bmp;
    }

    private static BitmapImage? DecodeMapImage(MapInfo info)
    {
        if (!info.HasImage)
        {
            AppLog.Error("map", null, "地图底图缺失：" + info.ImagePath);
            return null;
        }

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(info.ImagePath, UriKind.Absolute);
            // OnLoad：读完就释放文件句柄，安装目录只读也不会被锁住
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            // 整图展示用不到 4096 全分辨率：限制解码宽度，4096 底图从约 64MB 降到约 16MB
            bmp.DecodePixelWidth = 2048;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex)
        {
            AppLog.Error("map", ex, "加载地图底图失败：" + info.ImagePath);
            return null;
        }
    }

    private async Task LoadMarkersAsync(string mapKey, int version)
    {
        try
        {
            var projected = await Task.Run(() => BuildProjectedMarkers(mapKey));
            if (disposed || version != loadVersion) return;
            loadedKey = mapKey;
            markers = projected;
            OnPropertyChanged(nameof(MarkerCountText));
            OnPropertyChanged(nameof(MapTitleText));
            RebuildOverlay();
        }
        catch (Exception ex)
        {
            AppLog.Error("map", ex, "读取地图点位失败：" + mapKey);
            AssetError = "读取地图点位失败：" + ex.Message;
        }
    }

    private ProjectedMarker[] BuildProjectedMarkers(string mapKey)
    {
        var map = repository.FindMap(mapKey);
        if (map == null) return Array.Empty<ProjectedMarker>();

        var source = repository.GetMarkers(mapKey);
        var result = new ProjectedMarker[source.Count];
        int n = 0;
        foreach (var m in source)
        {
            if (!MapProjection.TryNormalize(m.X, m.Y, map.Size, out double nx, out double ny)) continue;
            result[n++] = new ProjectedMarker(nx, ny, m.T);
        }
        if (n != result.Length) Array.Resize(ref result, n);
        return result;
    }

    // ---------------- 定位回调 ----------------

    private void OnLocatorChanged()
    {
        RefreshLocatorStatus();
        RefreshPosition();
    }

    private void RefreshLocatorStatus()
    {
        string status = locator.StatusText;
        if (status != locatorStatus)
        {
            locatorStatus = status;
            OnPropertyChanged(nameof(LocatorStatusText));
            OnPropertyChanged(nameof(LocatorChipText));
            OnPropertyChanged(nameof(LocatorDotBrush));
        }
        string? err = locator.ErrorText;
        if (err != locatorError)
        {
            locatorError = err;
            OnPropertyChanged(nameof(LocatorErrorText));
            OnPropertyChanged(nameof(HasLocatorError));
            OnPropertyChanged(nameof(LocatorDotBrush));
        }
    }

    private void RefreshPosition()
    {
        var pos = locator.Position;
        bool ok = false;
        double nx = 0, ny = 0;
        string key = "";

        if (pos != null && MapProjection.TryNormalizeMapKey(pos.Map, out key))
        {
            var map = repository.FindMap(key);
            // 越界坐标不可信：宁可不给位置，也不把角色画到地图外面
            if (map != null && MapProjection.IsInside(pos.X, pos.Y, map.Size)
                && MapProjection.TryNormalize(pos.X, pos.Y, map.Size, out nx, out ny))
                ok = true;
        }

        if (!ok)
        {
            if (!hasPosition) return;
            hasPosition = false;
            positionText = "等待定位器数据…";
            OnPropertyChanged(nameof(HasPosition));
            OnPropertyChanged(nameof(PlayerOnThisMap));
            OnPropertyChanged(nameof(PlayerMapHint));
            OnPropertyChanged(nameof(PositionText));
            OnPropertyChanged(nameof(LocatorDotBrush));
            PlayerChanged?.Invoke();
            return;
        }

        double facing = pos!.Facing;
        bool changed = !hasPosition
                       || key != playerMapKey
                       || Math.Abs(nx - playerNx) > 0.0002
                       || Math.Abs(ny - playerNy) > 0.0002
                       || Math.Abs(facing - playerFacing) > 0.5;
        if (!changed) return;

        hasPosition = true;
        playerMapKey = key;
        playerNx = nx;
        playerNy = ny;
        playerFacing = facing;
        playerRawX = pos.X;
        playerRawY = pos.Y;
        positionText = $"{MapNameOf(key)} · X {playerRawX:F0} · Y {playerRawY:F0} · 朝向 {facing:F0}°";

        OnPropertyChanged(nameof(HasPosition));
        OnPropertyChanged(nameof(PlayerNx));
        OnPropertyChanged(nameof(PlayerNy));
        OnPropertyChanged(nameof(PlayerFacing));
        OnPropertyChanged(nameof(PlayerMapKey));
        OnPropertyChanged(nameof(PlayerOnThisMap));
        OnPropertyChanged(nameof(PlayerMapHint));
        OnPropertyChanged(nameof(PositionText));
        OnPropertyChanged(nameof(LocatorDotBrush));
        PlayerChanged?.Invoke();
    }

    private static readonly Brush Green = MapBrush.FromHex("#6F8A5E");
    private static readonly Brush Gold = MapBrush.FromHex("#C49A5A");
    private static readonly Brush Red = MapBrush.FromHex("#B45A4A");
}
