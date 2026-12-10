using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Ipc;

// 注意：不要 `using System.Windows.Media.Animation;`——它的 Clock 会与 XingYuan.Core.Diagnostics.Clock 撞名，
// 所以 MainWindow 里的动画类型写成 System.Windows.Media.Animation.Storyboard 全名。

namespace XingYuan.App;

/// <summary>
/// Phase 0 的壳：只做“启动 Worker / 看状态 / 跑冒烟任务”。
/// 业务页面（一条龙、地图、家园）在 Phase 1 之后按 ViewModel 拆分，主窗口不再承载业务逻辑。
/// </summary>
public partial class MainWindow : Window
{
    private static readonly string AppData = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XingYuan");

    private readonly string _pipeName = Protocol.PipeName(Environment.UserName, PipeToken.LoadOrCreate(AppData));
    private readonly JobObject _job = new();
    private Process? _worker;
    private NamedPipeClientStream? _pipe;
    private CancellationTokenSource? _readCts;
    private long _requestId;
    private bool _started;
    private DateTime _lastHeartbeat = DateTime.UtcNow;
    private bool _recovering;
    private System.Windows.Threading.DispatcherTimer? _watchdog;

    // 两段判定：心跳停 2.0s 只算“疑似”，发一条 QueryState 探活；探活 0.5s 内没回包才判死。
    // 判定链在 Core.WorkerWatchdog 里（纯状态机、有单测），这里只负责收发与重启；
    // 下面这个 0.5s 与状态机里的 probeTimeout 是同一个口径，改一个记得改另一个。
    private readonly RequestTracker _requests = new();
    private readonly WorkerWatchdog _watchdogState = new();
    private const double ProbeTimeoutSeconds = 0.5;

    // 界面侧的临时状态（不进 IPC，不影响看门狗判定）
    private bool _connecting;
    private bool _followLog = true;
    private ScrollViewer? _logScroll;

    // 日志呼吸动画（Storyboard 资源 + 显式启停，见 StartLivePulse/StopLivePulse）
    private System.Windows.Media.Animation.Storyboard? _livePulse;
    private bool _pulseRunning;

    // 1-3：一条龙/续跑的界面侧状态（全部来自 QueryState 回包，不参与看门狗判定）
    private System.Windows.Threading.DispatcherTimer? _statePoller;
    private long _lastPollId;
    private string? _resumeTaskId;
    private string? _resumeRunId;

    private static string UiStatePath => Path.Combine(AppData, "ui-state.json");

    /// <summary>窗口位置/尺寸的持久化形状。只是"上次关在哪"，与业务无关。</summary>
    private sealed record UiState(double Left, double Top, double Width, double Height, bool Maximized);

    public MainWindow()
    {
        InitializeComponent();
        RestoreWindowBounds();
        PipeText.Text = $"pipe: {_pipeName}";
        Loaded += async (_, _) =>
        {
            Append("App 启动。点「启动 Worker」拉起执行进程。");
            // --autostart：开机自启/无人值守场景直接拉起 Worker；也是看门狗恢复路径的实测入口。
            if (Environment.GetCommandLineArgs().Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase)))
            {
                await StartWorkerAsync();
            }
        };
        // 日志自动跟随：模板里的滚动条要等加载后才有，所以延迟取一次 PART_ContentHost。
        LogBox.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnLogScrollChanged));
        Loaded += (_, _) => _logScroll = LogBox.Template?.FindName("PART_ContentHost", LogBox) as ScrollViewer;
        Closed += (_, _) => Shutdown();
        NavList.SelectionChanged += OnNavChanged;
        // XAML 里的初始选中发生在事件挂载之前，这里补一次同步，保证"选中项"和"内容区"开局就一致。
        SyncNavView();
        SyncActionButtons();

        // 日志呼吸点：只在“窗口激活且未最小化”时跑。永续动画会让渲染线程一直逐帧干活，
        // 8h 挂机工具不值得为一个小圆点常驻 30fps；失活/最小化即停。
        _livePulse = (System.Windows.Media.Animation.Storyboard)FindResource("LivePulse");
        Loaded += (_, _) => StartLivePulse();
        Activated += (_, _) => StartLivePulse();
        Deactivated += (_, _) => StopLivePulse();

        // 心跳看门狗：Worker 卡死/被杀时管道仍然“已连接”，只有心跳会停（评审 P2-6）。
        _watchdog = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _watchdog.Tick += async (_, _) => await WatchdogTickAsync();
        _watchdog.Start();

        // 1-3：链进度与可续运行靠轮询 QueryState 拿。5s 是人看“断在哪”的尺度，不必更快。
        _statePoller = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _statePoller.Tick += async (_, _) => await PollStateAsync();
        _statePoller.Start();
    }

    // ===== 窗口位置记忆：二次打开回到上次大小，符合桌面工具的直觉 =====

    private void RestoreWindowBounds()
    {
        try
        {
            if (!File.Exists(UiStatePath)) return;
            var state = JsonSerializer.Deserialize<UiState>(File.ReadAllText(UiStatePath));
            if (state is null || state.Width < 900 || state.Height < 640) return;

            var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            var target = new Rect(state.Left, state.Top, state.Width, state.Height);
            // 只接受"仍有一部分在屏幕内"的位置：换显示器/拔扩展屏后窗口不能跑到看不见的地方。
            if (target.IntersectsWith(screen))
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = target.Left;
                Top = target.Top;
            }

            Width = Math.Min(state.Width, screen.Width);
            Height = Math.Min(state.Height, screen.Height);
            if (state.Maximized) WindowState = WindowState.Maximized;
        }
        catch
        {
            // 状态文件坏了不该挡住启动
        }
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        try
        {
            // 最大化时 Current 是屏幕尺寸，取 RestoreBounds 才是"还原后的窗口"
            var bounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;
            if (bounds.Width < 1 || bounds.Height < 1) return;
            Directory.CreateDirectory(AppData);
            File.WriteAllText(UiStatePath, JsonSerializer.Serialize(new UiState(
                bounds.Left, bounds.Top, bounds.Width, bounds.Height, WindowState == WindowState.Maximized)));
        }
        catch
        {
            // 退出路径不抛异常
        }
    }

    // ===== 键盘快捷键：与同类工具的习惯对齐（Ctrl+L 清空、Ctrl+E 诊断） =====

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;

        if (e.Key == Key.L)
        {
            OnClearLogClicked(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.E)
        {
            OnDiagnosticsClicked(sender, e);
            e.Handled = true;
        }
    }

    // ===== 日志：自动跟随 + 复制 + 右键菜单 =====

    private void OnLogScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // 内容高度变化 = 新行进来，不算人为滚动；只有"高度没变、位置变了"才按用户操作处理。
        if (e.ExtentHeightChange != 0) return;
        if (e.VerticalChange < 0)
        {
            SetFollowLog(false);
        }
        else if (e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 4)
        {
            SetFollowLog(true);
        }
    }

    private void SetFollowLog(bool follow)
    {
        _followLog = follow;
        if (FollowToggle.IsChecked != follow) FollowToggle.IsChecked = follow;
    }

    private void OnFollowToggleClicked(object sender, RoutedEventArgs e)
    {
        _followLog = FollowToggle.IsChecked == true;
        if (_followLog) _logScroll?.ScrollToEnd();
    }

    private void ScrollLogToEnd() => _logScroll?.ScrollToEnd();

    private void OnCopyLogClicked(object sender, RoutedEventArgs e)
    {
        if (LogBox.Text.Length == 0) return;
        try
        {
            Clipboard.SetText(LogBox.Text);
            Append("全部日志已复制到剪贴板");
        }
        catch (Exception ex)
        {
            Append($"复制失败：{ex.Message}");
        }
    }

    private void OnSelectAllLogClicked(object sender, RoutedEventArgs e)
    {
        LogBox.SelectAll();
        LogBox.Focus();
    }

    private void OnOpenDataFolderClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppData);
            Process.Start("explorer.exe", AppData);
        }
        catch (Exception ex)
        {
            Append($"打开数据目录失败：{ex.Message}");
        }
    }

    private async Task WatchdogTickAsync()
    {
        if (!_started || _recovering) return;
        var now = Environment.TickCount64 / 1000.0;

        // 在途命令超时：发了没回（不是断线）也要报出来，否则界面永远“指令已发出”。
        var expired = _requests.TakeExpired(Clock.NowTicks());
        if (expired is { } timeout)
        {
            Append($"指令超时 #{timeout.Id} {timeout.Method}（>3s 未回包）");
        }

        var age = (DateTime.UtcNow - _lastHeartbeat).TotalSeconds;
        switch (_watchdogState.Observe(age, now))
        {
            case WatchdogVerdict.Probe:
                Append($"心跳中断 {age:F1}s，疑似失联，发探活请求");
                WorkerStateText.Text = "疑似失联（探活中）";
                var probeId = Interlocked.Increment(ref _requestId);
                _requests.Track(probeId, Methods.QueryState, Clock.NowTicks(), TimeSpan.FromSeconds(ProbeTimeoutSeconds));
                try
                {
                    await PipeFraming.WriteAsync(_pipe!, WireMessage.Command(probeId, Methods.QueryState));
                }
                catch (Exception ex)
                {
                    Append($"探活发送失败：{ex.Message}");
                }

                break;

            case WatchdogVerdict.ConfirmLost:
                Append($"{ProbeTimeoutSeconds:F1}s 探活无回包，判定 Worker 失联");
                await RecoverAsync(now);
                break;

            case WatchdogVerdict.Backoff:
                Append("5 分钟内已自动重启 3 次，停止自动恢复；请手动点「启动 Worker」并检查日志");
                WorkerStateText.Text = "失联（已停止自动恢复）";
                _started = false;
                SyncActionButtons();
                // 放弃恢复时也要把连接收掉，否则读线程仍挂在半死的管道上（句柄泄漏 + 迟到回包干扰界面）。
                try
                {
                    _readCts?.Cancel();
                    _pipe?.Dispose();
                }
                catch
                {
                    // 退出路径不抛异常
                }

                _pipe = null;
                break;
        }
    }

    private async Task RecoverAsync(double nowSeconds)
    {
        _recovering = true;
        try
        {
            WorkerStateText.Text = "失联";
            _requests.Clear();
            _watchdogState.OnHeartbeat();

            // 优雅收尾优先：先 Stop（Worker 会 ReleaseAll 按键），等 500ms 再 Kill。
            // 直接 Kill 会让按住的键留在系统里（这正是 P0-4 修过的坑）。
            // 但进程已经死了就别白等那 500ms——它是 3 秒口径里最贵的一段。
            var workerAlive = _worker is { HasExited: false };
            if (workerAlive)
            {
                try
                {
                    if (_pipe is { IsConnected: true })
                    {
                        var stopId = Interlocked.Increment(ref _requestId);
                        await PipeFraming.WriteAsync(_pipe, WireMessage.Command(stopId, Methods.Stop))
                            .WaitAsync(TimeSpan.FromMilliseconds(500));
                    }
                }
                catch
                {
                    // 卡死的 Worker 收不到也正常
                }
            }

            try
            {
                _readCts?.Cancel();
                _pipe?.Dispose();
            }
            catch
            {
                // 退出路径不抛异常
            }

            _pipe = null;
            _started = false;
            SyncActionButtons();
            _lastHeartbeat = DateTime.UtcNow;

            if (_worker is { HasExited: false })
            {
                if (!_worker.WaitForExit(500)) _worker.Kill();
                // 等旧进程真正退出：不等待就重启，新 Worker 会撞单实例互斥、直接退出码 2。
                _worker.WaitForExit(2000);
            }

            EnsureWorker();
            await ConnectAsync();
            _started = true;
            SyncActionButtons();
            _watchdogState.OnRestarted(nowSeconds);
            WorkerStateText.Text = "已连接（已重启 Worker）";
            Append("Worker 已重启并重新连接");
        }
        catch (Exception ex)
        {
            Append($"恢复失败：{ex.Message}（请手动点「启动 Worker」）");
            WorkerStateText.Text = "失联";
        }
        finally
        {
            _recovering = false;
        }
    }

    private void OnNavChanged(object sender, SelectionChangedEventArgs e) => SyncNavView();

    /// <summary>
    /// 每个模块的占位文案：副标、一句话说明、已规划的检索标签。
    /// 全部来自 docs/功能清单.csv，不写"已实现"，只说明"接入后做什么"。
    /// </summary>
    private static readonly Dictionary<string, (string Sub, string Desc, string[] Tags)> ModuleMeta = new()
    {
        ["一条龙"] = ("D A I L Y",
            "日常链路由任务图串联：登录领奖 → 邮件商城 → 剧情跳过 → 自动拾取 → 委托副本；关键步骤失败即停，可选步骤继续，中断后从检查点续跑。",
            new[] { "登录领奖", "剧情跳过", "自动拾取", "检查点续跑" }),
        ["实时辅助"] = ("A S S I S T",
            "识别当前界面状态并给出实时提示：场景分类、可交互白名单、屏幕指引线；前台与几何守门失焦即拒发，不接管键鼠。",
            new[] { "场景识别", "屏幕指引", "前台守门" }),
        ["地图与路线"] = ("M A P",
            "配置表点位 → 1m 导航网格 → A* 寻路 → 纯追踪脱困；支持分段录制与单段回放，失败可只重录一段。",
            new[] { "地图数据", "A* 寻路", "分段录制" }),
        ["家园自动化"] = ("H O M E",
            "家园全链：订单 → 配方 → 材料 → 设施 → 行情出售；流水先写后点，回执核对，未决交易可对账。",
            new[] { "订单", "产线", "回执核对" }),
        ["设置与诊断"] = ("S E T T I N G S",
            "诊断包（帧时间线 + 步骤 + 日志尾部 + 缩略图）、配置热更、录制回放素材的保留策略。",
            new[] { "诊断包", "配置热更", "录制保留" }),
    };

    /// <summary>把"选中的模块"同步到内容区：总览显示状态卡与日志，其它模块显示统一空状态。</summary>
    private void SyncNavView()
    {
        if (NavList.SelectedItem is not ListBoxItem item || item.Content is not string name) return;

        var isOverview = name == "总览";
        StatusBarText.Text = isOverview
            ? "总览 · Worker 状态与运行日志"
            : $"{name} · Phase 1 接入前仅预览模块导航";

        // Phase 0 还没有业务页：非总览统一显示空状态，避免点了导航却像"没反应"。
        OverviewPanel.Visibility = isOverview ? Visibility.Visible : Visibility.Collapsed;
        PagePlaceholder.Visibility = isOverview ? Visibility.Collapsed : Visibility.Visible;
        PlaceholderTitle.Text = $"{name} · 建设中";
        // 空状态图标跟随所选模块（导航项的 Tag 就是图标几何），让用户确认"点中的确实是这一页"。
        if (item.Tag is Geometry icon) PlaceholderIcon.Data = icon;

        if (!ModuleMeta.TryGetValue(name, out var meta)) return;
        PlaceholderSub.Text = meta.Sub;
        PlaceholderDesc.Text = meta.Desc;
        PlaceholderTags.Children.Clear();
        foreach (var tag in meta.Tags)
        {
            PlaceholderTags.Children.Add(new Border
            {
                Style = (Style)FindResource("TagPill"),
                Child = new TextBlock
                {
                    Text = tag,
                    FontSize = 10.5,
                    Foreground = (Brush)FindResource("DimBrush"),
                },
            });
        }
    }

    /// <summary>
    /// 按钮可用性跟随连接状态：未连接时冒烟/停止/诊断置灰（ToolTip 说明原因），
    /// 已连接时「启动」置灰防重复点击。只在 _started 变化的既有路径上调用，不引入新状态。
    /// </summary>
    private void SyncActionButtons()
    {
        StartButton.IsEnabled = !_started && !_connecting;
        SmokeButton.IsEnabled = _started;
        StopButton.IsEnabled = _started;
        DiagnosticsButton.IsEnabled = _started;
        // 有可续的运行才亮：没跑过、刚跑完、未连接都是灰的。
        ResumeButton.IsEnabled = _started && !_connecting && _resumeRunId is not null;
    }

    private void OnClearLogClicked(object sender, RoutedEventArgs e)
    {
        LogBox.Clear();
        LogCountText.Text = "0 行";
        LogEmptyHint.Visibility = Visibility.Visible;
    }

    // ===== 自定义标题栏（WindowStyle=None + WindowChrome）：可拖、可双击最大化、可缩放 =====

    private void OnTitleBarMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        if (e.ButtonState != MouseButtonState.Pressed) return;
        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // 松手瞬间到达的 MouseLeftButtonDown 会让 DragMove 抛异常，忽略即可（不是错误路径）。
        }
    }

    private void OnMinimizeClicked(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClicked(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void OnCloseClicked(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        // WM_GETMINMAXINFO 已把最大化约束到工作区，这里不再需要内缩补偿（内缩会露出底色缺口）。
        RootGrid.Margin = new Thickness(0);
        var maximized = WindowState == WindowState.Maximized;
        MaxIconPath.Data = (Geometry)FindResource(maximized ? "IconRestore" : "IconMax");
        MaxButton.ToolTip = maximized ? "还原" : "最大化";

        // 最小化时停掉呼吸点：窗口不可见时没必要让渲染线程持续逐帧干活。
        if (WindowState == WindowState.Minimized) StopLivePulse();
        else if (IsActive) StartLivePulse();
    }

    /// <summary>开呼吸动画。窗口失活/最小化会被 <see cref="StopLivePulse"/> 停掉，避免常驻逐帧渲染。</summary>
    private void StartLivePulse()
    {
        if (_livePulse is null || _pulseRunning) return;
        if (WindowState == WindowState.Minimized || !IsActive) return;
        _pulseRunning = true;
        _livePulse.Begin(this, true);
    }

    /// <summary>停呼吸动画并保持常亮，不停在“半透明”那一帧。</summary>
    private void StopLivePulse()
    {
        if (_livePulse is null || !_pulseRunning) return;
        _pulseRunning = false;
        _livePulse.Remove(this);
        LiveDot.Opacity = 1;
    }

    // ===== 无边框窗口最大化：约束到当前显示器的工作区 =====
    // WindowStyle=None + WindowChrome 的默认最大化会把窗口撑到屏幕外（每边多出边框宽度），
    // 表现为标题栏被裁、任务栏被盖。这是官方推荐的做法：在 WM_GETMINMAXINFO 里改尺寸。

    private const int WmGetMinMaxInfo = 0x0024;
    private const int MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public int Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrack;
        public NativePoint MaxTrack;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        (PresentationSource.FromVisual(this) as HwndSource)?.AddHook(ConstrainMaximizeToWorkArea);
    }

    private IntPtr ConstrainMaximizeToWorkArea(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmGetMinMaxInfo) return IntPtr.Zero;

        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return IntPtr.Zero;

        var mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        mmi.MaxPosition.X = info.Work.Left - info.Monitor.Left;
        mmi.MaxPosition.Y = info.Work.Top - info.Monitor.Top;
        mmi.MaxSize.X = info.Work.Right - info.Work.Left;
        mmi.MaxSize.Y = info.Work.Bottom - info.Work.Top;
        Marshal.StructureToPtr(mmi, lParam, true);
        handled = true;
        return IntPtr.Zero;
    }

    private async void OnStartClicked(object sender, RoutedEventArgs e) => await StartWorkerAsync();

    /// <summary>启动并连接 Worker。按钮、--autostart、看门狗恢复都走这一条路径，避免三份逻辑各写一遍。</summary>
    private async Task StartWorkerAsync()
    {
        if (_started || _connecting) return;
        // 连接最多等 10 秒，点完没反馈会让人以为没点上：期间把主按钮改成"连接中…"并禁点。
        _connecting = true;
        StartButtonText.Text = "连接中…";
        SyncActionButtons();
        try
        {
            EnsureWorker();
            await ConnectAsync();
            _started = true;
            WorkerStateText.Text = "已连接";
            Append($"已连接 Worker（pid={_worker?.Id}）");
        }
        catch (Exception ex)
        {
            Append($"连接失败：{ex.Message}");
            WorkerStateText.Text = "连接失败";
        }
        finally
        {
            _connecting = false;
            StartButtonText.Text = "启动 Worker";
            SyncActionButtons();
        }
    }

    private void EnsureWorker()
    {
        if (_worker is { HasExited: false }) return;

        // 发布包里 Worker 单独放 worker\ 子目录（自包含，免和 App 的 runtime 文件打架）；
        // 开发态则和 App 同目录。两处都找一遍。
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "worker", "XingYuan.Worker.exe"),
            Path.Combine(AppContext.BaseDirectory, "XingYuan.Worker.exe"),
        };
        var exe = candidates.FirstOrDefault(File.Exists);
        if (exe is null)
        {
            throw new FileNotFoundException(
                "找不到 XingYuan.Worker.exe（worker\\ 或同级目录）。请先 build，或运行 scripts\\publish-selfcontained.ps1", candidates[0]);
        }

        _worker = Process.Start(new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            // 自测开关默认是开的：不带 off 的话发布包里会带着会真发鼠标事件的 demo.actions。
            Arguments = $"--pipe {_pipeName} --selftest off",
        }) ?? throw new InvalidOperationException("Worker 启动失败");

        // 挂进 Job Object：App 异常退出/被杀时由内核收尸，避免 Worker 常驻。
        if (!_job.TryAssign(_worker.Id))
        {
            Append("警告：Worker 未能加入 Job Object，App 崩溃时可能残留 Worker 进程");
        }

        Append($"Worker 进程已拉起：{exe}");
    }

    private async Task ConnectAsync()
    {
        _pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!_pipe.IsConnected && DateTime.UtcNow < deadline)
        {
            try
            {
                await _pipe.ConnectAsync(300);
            }
            catch (TimeoutException)
            {
                // 继续等
            }
        }

        if (!_pipe.IsConnected) throw new TimeoutException("10 秒内没有连上 Worker 管道");

        // 连上就重置心跳基准：否则基准还是窗口构造时的老时间，第一拍就直接误判“失联”。
        _lastHeartbeat = DateTime.UtcNow;
        _watchdogState.OnHeartbeat();
        _requests.Clear();
        _diagnosticsRequests.Clear();

        _readCts = new CancellationTokenSource();
        _ = Task.Run(() => ReadLoopAsync(_pipe, _readCts.Token));
    }

    private async Task ReadLoopAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && pipe.IsConnected)
            {
                var message = await PipeFraming.ReadAsync(pipe, ct);
                if (message is null)
                {
                    Append("Worker 断开连接");
                    Dispatcher.Invoke(() => WorkerStateText.Text = "已断开");
                    break;
                }

                Dispatcher.Invoke(() => HandleMessage(message));
            }
        }
        catch (Exception ex)
        {
            Dispatcher.Invoke(() => Append($"读取失败：{ex.Message}"));
        }
    }

    private void HandleMessage(WireMessage message)
    {
        switch (message.Kind)
        {
            case Kinds.Hello:
                Append($"Worker 握手：版本 {message.Data?["workerVersion"]}，游戏进程 {message.Data?["gameProcess"]}");
                break;

            case Kinds.Heartbeat:
                // 心跳回来即撤销“疑似失联”；探活只是判定手段，它的回包同样作废。
                _lastHeartbeat = DateTime.UtcNow;
                if (_watchdogState.IsSuspect)
                {
                    _watchdogState.OnHeartbeat();
                    Append("心跳恢复，疑似失联已撤销");
                }

                var fps = message.Data?["fps"]?.GetValue<double>() ?? 0;
                var dropped = message.Data?["dropped"]?.GetValue<long>() ?? 0;
                FpsText.Text = fps > 0 ? $"{fps:F1}" : "--";
                DropText.Text = dropped.ToString();
                // 采集后端固定成产品里说法的拼写（WGC / BitBlt），别把枚举名原样丢给用户看。
                var mode = message.Data?["captureMode"]?.GetValue<string>();
                ModeText.Text = mode is null
                    ? "--"
                    : mode.Equals("wgc", StringComparison.OrdinalIgnoreCase) ? "WGC"
                    : mode.Equals("bitblt", StringComparison.OrdinalIgnoreCase) ? "BitBlt"
                    : mode;
                WorkerStateText.Text = message.Data?["state"]?.GetValue<string>() switch
                {
                    "running" => "运行中",
                    "idle" => "空闲",
                    "starting" => "启动中",
                    "stopping" => "停止中",
                    "paused" => "已暂停",
                    null => "已连接",
                    var s => s,
                };

                // 1-2 观察会话：只报“现在在哪一屏”。Unknown 是“认不出来”的正常状态，不是故障，
                // 所以显示 -- 而不是拿它当错误（发布包里没有锚点时也会一直是 --）。
                SceneText.Text = message.Data?["scene"]?.GetValue<string>() switch
                {
                    "World" => "场景 世界",
                    "Combat" => "场景 战斗",
                    "Dialog" => "场景 对话",
                    "MainMenu" => "场景 主菜单",
                    "Map" => "场景 地图",
                    "Home" => "场景 家园",
                    "Login" => "场景 登录",
                    "Loading" => "场景 加载中",
                    _ => "场景 --",
                };
                break;

            case Kinds.Reply:
                var tracked = _requests.Complete(message.RequestId);
                // 1-3：状态轮询的回包不进日志——5 秒一条，写进去会把真日志刷走。
                if (message.RequestId != _lastPollId)
                {
                    Append(message.Error is null
                        ? $"指令完成 #{message.RequestId}{(tracked ? "" : "（未在途，可能是迟到的回包）")}"
                        : $"指令失败 #{message.RequestId}：{message.Error}");
                }

                // 只认“这批诊断请求”的回包再弹资源管理器：其它命令将来也可能回 path，
                // 按字段名判断会让用户莫名其妙看到窗口被抢焦点。
                // 用集合而不是单个 id：长命令异步化后，连点两次导出会有两个请求同时在途，
                // 单字段只能记住最后一个，先回来的那个会被当成“别人的回包”悄悄丢掉。
                if (_diagnosticsRequests.Remove(message.RequestId) && message.Data?["path"]?.GetValue<string>() is { Length: > 0 } path)
                {
                    var bytes = message.Data?["bytes"]?.GetValue<long>() ?? 0;
                    var entries = message.Data?["entries"]?.GetValue<int>() ?? 0;
                    var frames = message.Data?["frames"]?.GetValue<int>() ?? 0;
                    var steps = message.Data?["steps"]?.GetValue<int>() ?? 0;
                    Append($"诊断包已生成：{path}（{bytes / 1024.0 / 1024.0:F1}MB，{entries} 个条目，帧样本 {frames}，步骤样本 {steps}）");
                    StatusBarText.Text = path;
                    try
                    {
                        System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
                    }
                    catch (Exception ex)
                    {
                        Append($"打开目录失败：{ex.Message}");
                    }
                }


                // 1-3：QueryState 的回包（带 resumableRuns）刷新「继续上次」与链进度。
                if (message.Data?["resumableRuns"] is System.Text.Json.Nodes.JsonArray resumable)
                {
                    ApplyResumeState(resumable, message.Data);
                }

                // 1-10：运行态存储自述（runStore / runStorePath / storageFallback）→ 降级黄条。
                // 只认字段在不在：老版本 Worker 不回这三个键时什么都不改，别把黄条闪成「正常」。
                ApplyStorageState(message.Data);
                break;

            case Kinds.Event:
                Append($"[{message.Method}] {message.Data}");
                break;
        }
    }

    private async void OnSmokeClicked(object sender, RoutedEventArgs e)
    {
        if (!_started)
        {
            Append("先启动 Worker");
            return;
        }

        await SendCommandAsync(Methods.StartTask, new System.Text.Json.Nodes.JsonObject
        {
            ["taskId"] = "capture.smoke",
        });
    }

    /// <summary>
    /// 1-3：5 秒一次的 QueryState —— 链进度和「继续上次」只能靠它拿（心跳里不塞这些字段，免得每秒一份）。
    /// 不走 SendCommandAsync：那条路每条指令写两行日志，5 秒一次会把真日志刷走。
    /// </summary>
    private async Task PollStateAsync()
    {
        var pipe = _pipe;
        if (pipe is not { IsConnected: true } || _connecting) return;
        var id = Interlocked.Increment(ref _requestId);
        _lastPollId = id;
        _requests.Track(id, Methods.QueryState, Clock.NowTicks(), TimeSpan.FromSeconds(3));
        try
        {
            await PipeFraming.WriteAsync(pipe, WireMessage.Command(id, Methods.QueryState, null));
        }
        catch (Exception ex)
        {
            _requests.Complete(id);
            Append($"状态轮询失败：{ex.Message}");
        }
    }

    /// <summary>
    /// QueryState 回包 → 「继续上次」与链进度。宿主已按启动时间倒序、并滤掉正常跑完的运行，
    /// 所以列表里第一条有步数的就是「上次断在哪」。
    /// </summary>
    private void ApplyResumeState(System.Text.Json.Nodes.JsonArray runs, System.Text.Json.Nodes.JsonNode? data)
    {
        var candidate = runs.OfType<System.Text.Json.Nodes.JsonObject>()
            .FirstOrDefault(r => (r["doneSteps"]?.GetValue<int>() ?? 0) > 0);
        _resumeTaskId = candidate?["taskId"]?.GetValue<string>();
        _resumeRunId = candidate?["runId"]?.GetValue<string>();
        ResumeButtonText.Text = _resumeTaskId is { Length: > 0 } task ? $"继续上次 · {task}" : "继续上次";

        var length = data?["chainLength"]?.GetValue<int>() ?? 0;
        // 单任务（链长 1）不占版面：只有真跑过一条龙才显示进度。
        if (length <= 1)
        {
            ChainText.Visibility = Visibility.Collapsed;
        }
        else
        {
            var index = Math.Clamp(data?["chainIndex"]?.GetValue<int>() ?? 0, 0, length);
            ChainText.Text = $"链 {index}/{length} · {ChainStatusText(data?["chainStatus"]?.GetValue<string>())}";
            ChainText.Visibility = Visibility.Visible;
        }

        SyncActionButtons();
    }

    private static string ChainStatusText(string? status) => status switch
    {
        "Running" => "进行中",
        "Succeeded" => "已完成",
        "Failed" => "失败",
        "Canceled" => "已取消",
        _ => "--",
    };

    private async void OnResumeClicked(object sender, RoutedEventArgs e)
    {
        if (!_started || _resumeRunId is null || _resumeTaskId is null)
        {
            Append("没有可续的运行");
            return;
        }

        Append($"继续上次：{_resumeTaskId}（from {_resumeRunId}）");
        await SendCommandAsync(Methods.StartTask, new System.Text.Json.Nodes.JsonObject
        {
            ["taskId"] = _resumeTaskId,
            ["resumeFrom"] = _resumeRunId,
        });
    }

    private async void OnStopClicked(object sender, RoutedEventArgs e)
    {
        if (!_started) return;
        await SendCommandAsync(Methods.Stop);
        WorkerStateText.Text = "已停止";
    }

    private readonly HashSet<long> _diagnosticsRequests = new();

    private async void OnDiagnosticsClicked(object sender, RoutedEventArgs e)
    {
        if (!_started)
        {
            Append("先启动 Worker");
            return;
        }

        // 打 zip + 抓一帧 + 读日志尾部：比普通指令慢，给足超时（几十 MB 日志时尤其明显）
        await SendCommandAsync(Methods.ExportDiagnostics, new System.Text.Json.Nodes.JsonObject
        {
            ["note"] = "app-ui",
        }, TimeSpan.FromSeconds(30), _diagnosticsRequests);
    }

    private async Task<long> SendCommandAsync(string method, System.Text.Json.Nodes.JsonNode? args = null, TimeSpan? timeoutOverride = null, HashSet<long>? trackIds = null)
    {
        if (_pipe is null || !_pipe.IsConnected)
        {
            Append("管道未连接");
            return 0;
        }

        var id = Interlocked.Increment(ref _requestId);
        // 先登记“这条回包要特别处理”再写管道：读循环是在另一条线程上收包的，
        // 写完之后再 Add 会有窗口期——回包先到就认不出来。
        trackIds?.Add(id);
        var timeout = timeoutOverride ?? TimeSpan.FromSeconds(method is Methods.StartTask or Methods.Stop ? 8 : 3);
        try
        {
            _requests.Track(id, method, Clock.NowTicks(), timeout);
            await PipeFraming.WriteAsync(_pipe, WireMessage.Command(id, method, args));
            Append($"→ {method} #{id}");
            return id;
        }
        catch (Exception ex)
        {
            trackIds?.Remove(id);
            _requests.Complete(id);
            Append($"发送失败：{ex.Message}");
            return 0;
        }
    }

    private void Append(string line)
    {
        // 长时间挂机时日志会一直加，TextBox 里几十万行不仅吃内存，滚动也变卡。
        // 只保留最近 1500 行，超出就整块裁掉前 500 行（裁一次的成本远小于每行都判断）。
        if (LogBox.LineCount > MaxLogLines)
        {
            var lines = LogBox.Text.Split('\n');
            LogBox.Text = string.Join('\n', lines.Skip(MaxLogLines - KeepLogLines));
            LogBox.CaretIndex = LogBox.Text.Length;
        }

        LogBox.AppendText($"{DateTime.Now:HH:mm:ss}  {line}{Environment.NewLine}");
        // 日志卡右上角的行数：复用同一份裁剪结果，不额外读 Text。
        LogCountText.Text = $"{LogBox.LineCount} 行";
        LogEmptyHint.Visibility = Visibility.Collapsed;
        // 只有"自动跟随"开着才拽到底部；用户往上翻看旧日志时不该被新行顶走。
        if (_followLog) ScrollLogToEnd();
    }

    private const int MaxLogLines = 1500;
    private const int KeepLogLines = 1000;

    private void Shutdown()
    {
        _watchdog?.Stop();
        _statePoller?.Stop();
        // 先请求 Worker 停止（它会 ReleaseAll 按键），再断开、再等待，最后才 Kill。
        // 直接 Kill 会让“按住的 W/鼠标键”留在系统里（Phase 0 评审 P0-4）。
        try
        {
            if (_pipe is { IsConnected: true })
            {
                PipeFraming.WriteAsync(_pipe, WireMessage.Command(++_requestId, Methods.Stop))
                    .Wait(TimeSpan.FromMilliseconds(500));
            }
        }
        catch
        {
            // 退出路径不抛异常
        }

        try
        {
            _readCts?.Cancel();
            _pipe?.Dispose();
        }
        catch
        {
            // 同上
        }

        try
        {
            if (_worker is { HasExited: false })
            {
                if (!_worker.WaitForExit(500)) _worker.Kill();
            }
        }
        catch
        {
            // 忽略
        }

        _job.Dispose();
    }
}



