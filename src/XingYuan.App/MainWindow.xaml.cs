using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using XingYuan.Core.Ipc;

namespace XingYuan.App;

/// <summary>
/// 主窗口：骨架 + 导航 + 顶栏/状态栏。
/// 服务会话在 MainWindow.Session.cs，窗口外壳在 MainWindow.Shell.cs，页面在 Pages/。
/// 这里不写业务——任务、总览、设置各自的逻辑都在自己的页面里。
/// </summary>
public partial class MainWindow : Window
{
    /// <summary>界面侧的状态快照（心跳与 QueryState 都收敛到这里）。</summary>
    internal AppState State { get; } = new();

    /// <summary>本地设置（任务页开关、采集设置四项、导航折叠）。</summary>
    internal LocalSettings Settings { get; } = LocalSettings.Load();

    private string? _connectionNote;
    private string _currentPage = "overview";
    private bool _navCompact;
    private bool _suppressNavEvent;

    private sealed record NavEntry(string Key, string Title, string Sub, string IconKey, string Group, bool Placeholder = false);

    // 导航项：运行（总览是首页）/ 游戏 / 工具。改导航只改这张表。
    // Placeholder=true 的项仍可点进去，但进去的是说明页（"待接入"角标说的就是这件事）。
    private static readonly NavEntry[] NavEntries =
    {
        new("overview", "总览", "今日状态一览", "IconOverview", "run"),
        new("task", "任务", "四张任务卡", "IconChain", "run"),
        new("map", "地图与路线", "点位与传送", "IconMap", "game"),
        new("home", "家园自动化", "委托自动化 · 未接通", "IconHome", "game", true),
        new("assist", "实时辅助", "屏幕指引 · 未接通", "IconAssist", "game", true),
        new("settings", "设置与诊断", "采集与台账", "IconSettings", "tool"),
        new("history", "历史", "抽卡历史与统计", "IconChain", "tool"),
        new("about", "关于", "版本与许可", "IconInfo", "tool"),
    };

    public MainWindow()
    {
        InitializeComponent();
        RestoreWindowBounds();
        ShortcutText.Text = UiText.StatusShortcuts;
        EmergencyStopText.Text = UiText.EmergencyStop;
        EmergencyStopButton.ToolTip = UiText.EmergencyStopTip;
        _navCompact = Settings.NavCollapsed;
        ApplyNavCompact();
        BuildNav();

        OverviewPage.Host = this;
        TaskPage.Host = this;
        SettingsPage.Host = this;
        MapPage.Host = this;
        PlaceholderPage.Host = this;
        AboutPage.Host = this;

        AppStateChanged += UpdateChrome;
        Loaded += async (_, _) =>
        {
            Append("星原助手启动。点「启动服务」拉起执行进程。");
            LoadAccounts();
            Navigate("overview");
            UpdateChrome();
            // --autostart：开机自启/无人值守场景直接拉起服务；也是看门狗恢复路径的实测入口。
            if (Environment.GetCommandLineArgs().Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase)))
            {
                await StartWorkerAsync();
            }
        };
        Closed += (_, _) => Shutdown();
        StartTimers();
    }

    // ===== 导航 =====

    private void BuildNav()
    {
        NavRun.Items.Clear();
        NavGame.Items.Clear();
        NavTool.Items.Clear();

        foreach (var entry in NavEntries)
        {
            var item = new ListBoxItem
            {
                Content = BuildNavContent(entry),
                Tag = (Geometry)FindResource(entry.IconKey),
                Uid = entry.Key,
                // 直接塞 ListBoxItem 时不会套 ItemContainerStyle，样式得自己给。
                Style = (Style)FindResource("NavItemStyle"),
            };
            AutomationProperties.SetHelpText(item, _navCompact ? string.Empty : entry.Sub);
            var list = entry.Group switch
            {
                "run" => NavRun,
                "tool" => NavTool,
                _ => NavGame,
            };
            list.Items.Add(item);
        }

        SelectNav(_currentPage);
    }

    /// <summary>导航项内容：标题 +「待接入」浅蓝角标；折叠时只留图标。</summary>
    private object BuildNavContent(NavEntry entry)
    {
        if (_navCompact) return string.Empty;
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(new TextBlock { Text = entry.Title, VerticalAlignment = VerticalAlignment.Center });
        if (entry.Placeholder)
        {
            panel.Children.Add(new Border
            {
                Style = (Style)FindResource("NavBadge"),
                Margin = new Thickness(6, 0, 0, 0),
                Child = new TextBlock
                {
                    Text = UiText.NavBadgeTodo,
                    FontSize = 9.5,
                    Foreground = (Brush)FindResource("Accent2Brush"),
                },
            });
        }

        return panel;
    }

    private void OnNavSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressNavEvent) return;
        if (sender is not ListBox { SelectedItem: ListBoxItem item } || item.Uid is not { Length: > 0 } key) return;
        Navigate(key);
    }

    /// <summary>切页（导航、任务页"运行后打开总览"都走这里）。</summary>
    public void Navigate(string key)
    {
        _currentPage = key;
        SelectNav(key);

        var entry = NavEntries.FirstOrDefault(n => n.Key == key);
        var isPlaceholder = entry?.Placeholder == true;
        OverviewPage.Visibility = key == "overview" ? Visibility.Visible : Visibility.Collapsed;
        TaskPage.Visibility = key == "task" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = key == "settings" ? Visibility.Visible : Visibility.Collapsed;
        MapPage.Visibility = key == "map" ? Visibility.Visible : Visibility.Collapsed;
        PlaceholderPage.Visibility = isPlaceholder ? Visibility.Visible : Visibility.Collapsed;
        AboutPage.Visibility = key == "about" ? Visibility.Visible : Visibility.Collapsed;
        // 历史页是懒创建的（MainWindow.xaml 里没有声明它）：没进过这一页就不实例化、不去读库。
        if (key == "history" || _historyPage is not null)
        {
            HistoryPageView.Visibility = key == "history" ? Visibility.Visible : Visibility.Collapsed;
        }

        if (isPlaceholder) PlaceholderPage.Show(entry!.Title, entry.Sub);
    }

    private void SelectNav(string key)
    {
        // 三组导航互斥：选中一组时清掉另外两组的选中态。
        _suppressNavEvent = true;
        foreach (var list in new[] { NavRun, NavGame, NavTool })
        {
            list.SelectedItem = list.Items.OfType<ListBoxItem>().FirstOrDefault(i => i.Uid == key);
        }

        _suppressNavEvent = false;
    }

    private void OnNavToggleClicked(object sender, RoutedEventArgs e)
    {
        _navCompact = !_navCompact;
        Settings.NavCollapsed = _navCompact;
        Settings.Save();
        ApplyNavCompact();
        BuildNav();
    }

    private void ApplyNavCompact()
    {
        NavBorder.Width = _navCompact ? 56 : 196;
        NavGroups.Margin = _navCompact ? new Thickness(6, 10, 6, 0) : new Thickness(10, 10, 10, 0);
        NavToggleText.Text = _navCompact ? UiText.ExpandNav : UiText.CollapseNav;
        var labels = Visibility.Collapsed;
        NavLabelRun.Visibility = labels;
        NavLabelGame.Visibility = labels;
        NavLabelTool.Visibility = labels;
        // 折叠时用户卡也收起，只留「展开导航」按钮。
        UserCard.Visibility = _navCompact ? Visibility.Collapsed : Visibility.Visible;
    }

    // ===== 顶栏与状态栏 =====

    private async void OnServiceButtonClicked(object sender, RoutedEventArgs e)
    {
        if (IsStarted)
        {
            await RestartWorkerAsync();
        }
        else
        {
            await StartWorkerAsync();
        }
    }

    /// <summary>顶栏红色急停：服务在跑才可点，直接发停止指令；F10 热键是同一动作的键盘入口。</summary>
    private async void OnEmergencyStopClicked(object sender, RoutedEventArgs e)
    {
        if (!IsStarted) return;
        await SendCommandAsync(Methods.Stop);
    }

    /// <summary>
    /// 顶栏与状态栏：只更新文字与圆点颜色，不做动画。
    /// 状态永远有文字可读，颜色只是辅助（方案 9）。
    /// </summary>
    private void UpdateChrome()
    {
        GameText.Text = State.GameFound ? "游戏窗口 已找到" : "游戏窗口 未找到";
        GameDot.Fill = (Brush)FindResource(!IsStarted
            ? "FaintBrush"
            : State.GameFound ? "OkBrush" : "WaitBrush");

        // 任务运行中采集方式只读：这里只提示，切换入口在设置页。
        ModeText.Text = State.TaskRunning ? $"采集方式 {State.CaptureMode}（运行中只读）" : $"采集方式 {State.CaptureMode}";

        ServiceButtonText.Text = IsConnecting ? "连接中…" : IsStarted ? UiText.RestartService : UiText.StartService;
        ServiceButton.IsEnabled = !IsConnecting;
        EmergencyStopButton.IsEnabled = IsStarted && !IsConnecting;

        // 档案切换的进度/失败原因优先：它比「已连接」更能解释当前为什么不能干活。
        var status = _accountNote ?? _connectionNote ?? State.WorkerState;
        StatusText.Text = status;
        StatusDot.Fill = (Brush)FindResource(status switch
        {
            "运行中" or "空闲" or "已连接" or "已连接（已重启服务）" => "OkBrush",
            "疑似失联（探活中）" or "已暂停" or "启动中" or "停止中" => "WaitBrush",
            "已断开" or "连接失败" or "失联" or "失联（已停止自动恢复）" => "ErrBrush",
            _ => "FaintBrush",
        });
        StatusScene.Text = State.Scene;
        StatusFps.Text = State.Fps > 0 ? $"帧率 {State.Fps:F1}" : "帧率 --";
        StatusDrop.Text = $"{UiText.LabelDropFrames} {State.Dropped}";
        // 导航底部用户卡：状态与状态栏同源，不另开一条探测。
        UserStatusText.Text = UiText.UserTaskLine(status);
    }
}
