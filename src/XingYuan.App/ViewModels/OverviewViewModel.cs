using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using MapApp;
using XingYuan.App.Infrastructure;
using XingYuan.App.Services;
using XingYuan.Core.Framework;
using XingYuan.Core.Windowing;

namespace XingYuan.App.ViewModels;

public sealed class OverviewViewModel : ObservableObject, IDisposable
{
    private readonly WorkerService worker = new();
    private readonly Dispatcher dispatcher;
    private readonly Action onWorkerChanged;
    private readonly Action<string> onWorkerLog;

    private TaskState _state = TaskState.Disconnected;
    private GameWindowInfo? _game;
    private bool _disposed;
    private bool _shutdown;
    private CancellationTokenSource? _connectCts;
    private readonly object _connectLock = new();

    public ObservableCollection<string> Diagnostics { get; } = new();

    public OverviewViewModel()
    {
        dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        // 保留委托引用，关闭时才能准确退订（匿名 lambda 无法退订）。
        onWorkerChanged = () => dispatcher.InvokeAsync(RefreshState);
        onWorkerLog = line => dispatcher.InvokeAsync(() => AddDiagnostic(line));
        worker.Changed += onWorkerChanged;
        worker.Log += onWorkerLog;
        ReconnectCommand = new AsyncRelayCommand(ReconnectAsync);
        StartOnedragonCommand = new RelayCommand(() => AddDiagnostic("任务系统待接入：本切片未实现任务图与自动化。"), () => false);
    }

    public AsyncRelayCommand ReconnectCommand { get; }

    public RelayCommand StartOnedragonCommand { get; }

    // ---- Worker 状态 ----
    public string WorkerStatusText => StateText(_state);

    public string WorkerStatusDetail => _state == TaskState.Disconnected ? "未连接" : $"已连接 · {StateText(_state)}";

    public Brush WorkerDotBrush => StateBrush(_state);

    public string WorkerChipText => _state == TaskState.Disconnected ? "Worker 未连接" : $"Worker {StateText(_state)}";

    public bool IsConnected => _state != TaskState.Disconnected;

    // ---- 游戏状态 ----
    public string GameChipText => _game is { IsDetected: true } ? "游戏已识别" : "游戏未识别";

    public Brush GameDotBrush => _game is { IsDetected: true } ? Green : Faint;

    public string GameSubText => _game is { IsDetected: true } info
        ? $"已识别到游戏窗口 · {info.ClientWidth}×{info.ClientHeight} · {info.Dpi} DPI"
        : "未识别到游戏窗口 · 待接入";

    // ---- 空状态提示 ----
    public string EmptyHint
    {
        get
        {
            if (worker.LastError is { } err && worker.WorkerPath == "") return err;
            if (_state == TaskState.Disconnected) return "Worker 未连接，点击「重新连接」。";
            return "";
        }
    }

    public async Task InitializeAsync()
    {
        AddDiagnostic("总览页启动");
        DetectGame();
        await ReconnectAsync();
    }

    /// <summary>
    /// 重新连接 Worker。每次调用建立一个新的可取消连接 token；重复重连会替换上一个
    /// token（上一个连接流程随之被取消），关闭流程通过 <see cref="CancelConnect"/> 中断正在进行的连接重试。
    /// </summary>
    private async Task ReconnectAsync()
    {
        AddDiagnostic("正在连接 Worker…");
        CancellationToken token;
        CancellationTokenSource? previous;
        lock (_connectLock)
        {
            if (_shutdown) return; // 已开始关闭：不再发起新连接
            previous = _connectCts;
            _connectCts = new CancellationTokenSource();
            token = _connectCts.Token;
        }
        // 先取消再释放上一轮连接：否则旧 ConnectAsync 仍持有已释放的 CTS，
        // 后续注册取消回调会抛 ObjectDisposedException，日志里会出现假异常。
        if (previous != null)
        {
            try { previous.Cancel(); } catch { /* 已取消或已释放 */ }
            try { previous.Dispose(); } catch { /* 旧连接可能仍在使用 token */ }
        }
        try
        {
            // 连接在后台线程执行，避免 WorkerClient 内部的 IPC 续体捕获 UI 同步上下文。
            await Task.Run(() => worker.ConnectAsync(token), token);
            OnPropertyChanged(nameof(EmptyHint));
        }
        catch (OperationCanceledException)
        {
            AddDiagnostic("连接已取消");
        }
        catch (Exception ex)
        {
            AddDiagnostic("连接异常: " + ex.Message);
        }
        RefreshState();
    }

    /// <summary>取消正在进行的连接（含 3×5 秒的连接重试），不抛异常。</summary>
    private void CancelConnect()
    {
        lock (_connectLock)
        {
            try { _connectCts?.Cancel(); } catch { /* 已释放，忽略 */ }
        }
    }

    private void RefreshState()
    {
        _state = worker.State;
        OnPropertyChanged(nameof(WorkerStatusText));
        OnPropertyChanged(nameof(WorkerStatusDetail));
        OnPropertyChanged(nameof(WorkerDotBrush));
        OnPropertyChanged(nameof(WorkerChipText));
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(EmptyHint));
    }

    private void DetectGame()
    {
        try
        {
            // 严格模式：只认白名单进程，浏览器/启动器的标题兜底不算「已识别」。
            _game = GameWindowFinder.FindGameWindowStrict();
        }
        catch (Exception ex)
        {
            AppLog.Error("overview", ex, "游戏窗口识别失败");
            _game = null;
        }
        OnPropertyChanged(nameof(GameChipText));
        OnPropertyChanged(nameof(GameDotBrush));
        OnPropertyChanged(nameof(GameSubText));
        if (_game is { IsDetected: true } g)
            AddDiagnostic($"已识别到游戏窗口: {g.ProcessName} {g.ClientWidth}×{g.ClientHeight} @{g.Dpi}DPI 原点({g.ClientScreenX},{g.ClientScreenY})");
        else
            AddDiagnostic("未识别到游戏窗口（游戏自动化待接入）");
    }

    /// <summary>
    /// 唯一允许修改 <see cref="Diagnostics"/> 的入口。ObservableCollection 绑定到 ListBox 后，
    /// 在非 UI 线程上增删会让 ItemContainerGenerator 计数与实际不一致并抛
    /// InvalidOperationException，因此这里强制回到 UI 线程。
    /// </summary>
    private void AddDiagnostic(string line)
    {
        if (!dispatcher.CheckAccess())
        {
            dispatcher.InvokeAsync(() => AddDiagnostic(line));
            return;
        }
        Diagnostics.Add($"{DateTime.Now:HH:mm:ss}  {line}");
        while (Diagnostics.Count > 500) Diagnostics.RemoveAt(0);
    }

    /// <summary>
    /// 关闭窗口前调用：先取消正在进行的连接，再退订事件并停止 Worker。重复调用安全（幂等）。
    /// 关闭总预算为 <see cref="WorkerService.ShutdownBudget"/>（8 秒），覆盖「正在连接重试」的场景；
    /// 取消或超时都继续收尾，不会留下 Worker 进程，也不会让窗口无限等待。
    /// </summary>
    public async Task ShutdownAsync()
    {
        if (_shutdown) return;
        _shutdown = true;
        CancelConnect();
        Unsubscribe();
        try
        {
            using var budget = new CancellationTokenSource(WorkerService.ShutdownBudget);
            await Task.Run(() => worker.StopAsync(graceful: true, budget.Token));
        }
        catch (Exception ex) { AppLog.Error("overview", ex, "关闭 Worker 失败"); }
    }

    private void Unsubscribe()
    {
        worker.Changed -= onWorkerChanged;
        worker.Log -= onWorkerLog;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelConnect();
        Unsubscribe();
        lock (_connectLock) { _connectCts?.Dispose(); _connectCts = null; }
        _ = worker.DisposeAsync();
    }

    // ---- 状态映射 ----
    private static string StateText(TaskState s) => s switch
    {
        TaskState.Idle => "空闲",
        TaskState.Starting => "启动中",
        TaskState.Running => "运行中",
        TaskState.Paused => "已暂停",
        TaskState.Stopping => "停止中",
        TaskState.Completed => "已完成",
        TaskState.Cancelled => "已取消",
        TaskState.Failed => "失败",
        _ => "未连接",
    };

    private static readonly Brush Green = Frozen("#6F8A5E");
    private static readonly Brush Blue = Frozen("#5E7FA3");
    private static readonly Brush Gold = Frozen("#C49A5A");
    private static readonly Brush Red = Frozen("#B45A4A");
    private static readonly Brush Faint = Frozen("#9A8570");

    private static Brush StateBrush(TaskState s) => s switch
    {
        TaskState.Idle => Green,
        TaskState.Starting => Blue,
        TaskState.Running => Green,
        TaskState.Paused => Gold,
        TaskState.Stopping => Gold,
        TaskState.Completed => Green,
        TaskState.Cancelled => Red,
        TaskState.Failed => Red,
        _ => Faint,
    };

    private static Brush Frozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}
