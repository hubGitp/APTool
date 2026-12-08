using System.ComponentModel;
using System.Windows.Media;
using MapApp;
using XingYuan.App.Infrastructure;

namespace XingYuan.App.ViewModels;

/// <summary>
/// 外壳：负责「总览 / 地图与路线」切换，并把总览页的状态转发给标题栏与状态栏。
/// 地图页按需创建（首次点击侧栏才创建并启动定位器），总览页保持现状。
/// </summary>
public sealed class ShellViewModel : ObservableObject, IDisposable
{
    private readonly OverviewViewModel overview = new();
    private MapViewModel? map;
    private object currentView;
    private bool isMapPage;
    private bool disposed;

    public ShellViewModel()
    {
        currentView = overview;
        overview.PropertyChanged += OnOverviewPropertyChanged;
        ShowOverviewCommand = new RelayCommand(ShowOverview);
        ShowMapCommand = new RelayCommand(ShowMap);
    }

    public OverviewViewModel Overview => overview;

    public MapViewModel? Map => map;

    /// <summary>内容区当前页面（MainWindow 用 ContentControl + DataTemplate 呈现）。</summary>
    public object CurrentView
    {
        get => currentView;
        private set => Set(ref currentView, value);
    }

    public bool IsMapPage
    {
        get => isMapPage;
        private set
        {
            if (Set(ref isMapPage, value)) OnPropertyChanged(nameof(IsOverviewPage));
        }
    }

    public bool IsOverviewPage => !isMapPage;

    public RelayCommand ShowOverviewCommand { get; }
    public RelayCommand ShowMapCommand { get; }

    // ---- 标题栏 / 状态栏绑定（转发总览页） ----
    public string GameChipText => overview.GameChipText;
    public Brush GameDotBrush => overview.GameDotBrush;
    public string WorkerChipText => overview.WorkerChipText;
    public Brush WorkerDotBrush => overview.WorkerDotBrush;
    public AsyncRelayCommand ReconnectCommand => overview.ReconnectCommand;

    // ---- 状态栏定位器（地图页未创建时显示未启动） ----
    public string LocatorChipText => map?.LocatorChipText ?? "Locator 未启动";
    public Brush LocatorDotBrush => map?.LocatorDotBrush ?? Faint;

    public Task InitializeAsync() => overview.InitializeAsync();

    /// <summary>关闭窗口前调用：先停定位器（含 Python 子进程），再停 Worker。</summary>
    public async Task ShutdownAsync()
    {
        try { map?.Shutdown(); }
        catch (Exception ex) { AppLog.Error("shell", ex, "停止定位器失败"); }
        await overview.ShutdownAsync();
    }

    private void ShowOverview()
    {
        IsMapPage = false;
        CurrentView = overview;
    }

    private async void ShowMap()
    {
        try
        {
            if (map == null)
            {
                map = new MapViewModel();
                map.PropertyChanged += OnMapPropertyChanged;
                OnPropertyChanged(nameof(Map));
            }
            IsMapPage = true;
            CurrentView = map;
            // 定位器按需启动：只有真正进入地图页才拉起
            await map.ActivateAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("shell", ex, "打开地图页失败");
        }
    }

    private void OnOverviewPropertyChanged(object? sender, PropertyChangedEventArgs e)
        => OnPropertyChanged(e.PropertyName);

    private void OnMapPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MapViewModel.LocatorChipText) or nameof(MapViewModel.LocatorDotBrush))
            OnPropertyChanged(e.PropertyName);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        overview.PropertyChanged -= OnOverviewPropertyChanged;
        if (map != null)
        {
            map.PropertyChanged -= OnMapPropertyChanged;
            map.Dispose();
        }
        overview.Dispose();
    }

    private static readonly Brush Faint = Frozen("#9A8570");

    private static Brush Frozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}
