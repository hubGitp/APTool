using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using XingYuan.Core.Ipc;

namespace XingYuan.App.Pages;

/// <summary>
/// 任务页：左列任务卡片（来自 <see cref="TaskCards"/>），右列详情与设置。
/// 开关切换立即写入本地设置，不设"保存"按钮；运行中开关只读。
/// </summary>
public partial class TaskPage : UserControl
{
    private MainWindow? _host;
    private string _selectedKey = TaskCards.Daily;
    private string _filter = "all";
    private bool _wasRunning;
    private bool _stopping;

    public TaskPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>主窗口（由主窗口在构造时注入）。</summary>
    public MainWindow? Host
    {
        get => _host;
        set => _host = value;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        _host.AppStateChanged += Refresh;
        BuildFilters();
        BuildCards();
        BuildTriggers();
        BuildSwitches();
        Refresh();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        _host.AppStateChanged -= Refresh;
    }

    // ===== 列表 =====

    private void BuildFilters()
    {
        FilterPanel.Children.Clear();
        var groups = new (string Key, string Title, int Count)[]
        {
            ("all", "全部", TaskCards.All.Count),
            ("daily", "日常试跑", TaskCards.All.Count(c => c.Group == "daily")),
            ("self", "自检", TaskCards.All.Count(c => c.Group == "self")),
        };

        foreach (var group in groups)
        {
            var button = new ToggleButton
            {
                Content = $"{group.Title} {group.Count}",
                Style = (Style)FindResource("SegmentButton"),
                IsChecked = group.Key == _filter,
                Margin = new Thickness(0, 0, 8, 0),
            };
            var key = group.Key;
            button.Click += (_, _) =>
            {
                _filter = key;
                BuildFilters();
                BuildCards();
            };
            FilterPanel.Children.Add(button);
        }
    }

    private void BuildCards()
    {
        CardList.Children.Clear();
        var cards = TaskCards.All.Where(c => _filter == "all" || c.Group == _filter).ToList();
        CountText.Text = $"共 {cards.Count} 项";
        EmptyText.Visibility = cards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowAllButton.Visibility = cards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var card in cards)
        {
            var selected = card.Key == _selectedKey;
            var border = new Border
            {
                Style = (Style)FindResource("ListCard"),
                Margin = new Thickness(0, 0, 0, 8),
                Cursor = Cursors.Hand,
                BorderBrush = (Brush)FindResource(selected ? "AccentBrush" : "LineBrush"),
                Background = (Brush)FindResource(selected ? "AccentTintBrush" : "CardAltBrush"),
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = card.Title, Style = (Style)FindResource("SectionTitle") });
            text.Children.Add(new TextBlock
            {
                Text = card.Summary,
                Style = (Style)FindResource("FieldLabel"),
                Margin = new Thickness(0, 3, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            });
            Grid.SetColumn(text, 0);
            grid.Children.Add(text);

            // 右侧的"执行"提示：真正执行在右栏主按钮，双击卡片等同点它。
            var arrow = new Path
            {
                Data = (Geometry)FindResource("IconPlay"),
                Width = 12,
                Height = 12,
                Stretch = Stretch.Uniform,
                Fill = (Brush)FindResource(selected ? "AccentBrush" : "FaintBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(arrow, 1);
            grid.Children.Add(arrow);
            border.Child = grid;

            var captured = card;
            border.MouseLeftButtonUp += (_, e) =>
            {
                _selectedKey = captured.Key;
                BuildCards();
                Refresh();
                // 双击等同于点执行按钮。
                if (e.ClickCount == 2) _ = RunSelectedAsync();
            };
            CardList.Children.Add(border);
        }
    }

    private void BuildTriggers()
    {
        TriggerList.Children.Clear();
        foreach (var title in TaskCards.Triggers)
        {
            var border = new Border
            {
                Style = (Style)FindResource("ListCard"),
                Margin = new Thickness(0, 0, 0, 6),
                Opacity = 0.6,
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("SectionTitle") });
            text.Children.Add(new TextBlock
            {
                Text = TaskCards.TriggerNote,
                Style = (Style)FindResource("FieldLabel"),
                Margin = new Thickness(0, 3, 0, 0),
            });
            Grid.SetColumn(text, 0);
            grid.Children.Add(text);

            // 触发任务永远禁用并置灰：绝不显示成可用。
            var toggle = new ToggleButton
            {
                Style = (Style)FindResource("SwitchStyle"),
                IsEnabled = false,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "待实时辅助批次接入",
            };
            Grid.SetColumn(toggle, 1);
            grid.Children.Add(toggle);
            border.Child = grid;
            TriggerList.Children.Add(border);
        }
    }

    private void OnShowAllClicked(object sender, RoutedEventArgs e)
    {
        _filter = "all";
        BuildFilters();
        BuildCards();
    }

    // ===== 开关 =====

    private void BuildSwitches()
    {
        SwitchList.Children.Clear();
        if (_host is null) return;
        var settings = _host.Settings;

        AddSwitch("自动拾取", "任务开始后先执行拾取段", settings.Pickup, v => settings.Pickup = v);
        AddSwitch("剧情跳过", "拾取段结束后执行剧情段", settings.Dialog, v => settings.Dialog = v);
        AddSwitch("失败即停", "任一段失败就不再执行后面的段", settings.StopOnFail, v => settings.StopOnFail = v);
        AddSwitch("运行后打开总览", "执行结束后自动切到总览页", settings.OpenOverviewAfterRun, v => settings.OpenOverviewAfterRun = v);
    }

    private void AddSwitch(string title, string description, bool value, Action<bool> apply)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("SectionTitle") });
        text.Children.Add(new TextBlock
        {
            Text = description,
            Style = (Style)FindResource("FieldLabel"),
            Margin = new Thickness(0, 2, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });
        Grid.SetColumn(text, 0);
        grid.Children.Add(text);

        var toggle = new ToggleButton
        {
            Style = (Style)FindResource("SwitchStyle"),
            IsChecked = value,
            VerticalAlignment = VerticalAlignment.Center,
            Tag = title,
        };
        toggle.Click += (_, _) =>
        {
            apply(toggle.IsChecked == true);
            _host?.Settings.Save();
            Refresh();
        };
        Grid.SetColumn(toggle, 1);
        grid.Children.Add(toggle);
        SwitchList.Children.Add(grid);
    }

    // ===== 刷新 =====

    private void Refresh()
    {
        if (_host is null) return;
        var state = _host.State;
        var settings = _host.Settings;
        var card = TaskCards.All.FirstOrDefault(c => c.Key == _selectedKey) ?? TaskCards.All[0];

        DetailTitle.Text = card.Title;
        DetailSummary.Text = card.Summary;
        DetailSummary.ToolTip = card.Summary;

        var running = state.TaskRunning;
        if (_stopping && !running && state.WorkerState is not ("停止中" or "运行中")) _stopping = false;

        // 运行后打开总览：只在"从运行变成不运行"的那一刻切页。
        if (_wasRunning && !running && settings.OpenOverviewAfterRun) _host.Navigate("overview");
        _wasRunning = running;

        var noSteps = card.Key == TaskCards.Daily && !settings.Pickup && !settings.Dialog;
        var reason = !_host.IsStarted ? "先启动服务"
            : running ? "已有任务在运行，请先停止"
            : _stopping ? UiText.Stopping
            : !state.HasFrames ? "画面还不可用"
            : noSteps ? "至少选择一段"
            : null;

        WarnText.Text = reason is null ? string.Empty : reason;
        WarnText.Visibility = reason is null ? Visibility.Collapsed : Visibility.Visible;
        if (reason is not null && _host.IsStarted && !running && !state.GameFound && state.HasFrames)
        {
            // 没找到游戏窗口：允许启动，但要明说（方案 9）。
            WarnText.Text = "没找到游戏窗口，任务可能马上失败";
            WarnText.Visibility = Visibility.Visible;
        }

        RunButton.Content = _stopping ? UiText.Stopping : running ? UiText.Stop : UiText.StartTask;
        RunButton.Style = (Style)FindResource(running || _stopping ? "DangerButton" : "PrimaryButton");
        RunButton.IsEnabled = running ? !_stopping : reason is null;
        RunButton.ToolTip = running ? null : reason;

        PauseButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        PauseButton.Content = state.Paused ? UiText.Resume : UiText.Pause;
        PauseButton.IsEnabled = running && !_stopping;

        // 任务运行中开关只读并整体降低透明度：避免中途改组合把正在跑的链弄乱。
        foreach (var toggle in SwitchList.Children.OfType<Grid>()
                     .SelectMany(g => g.Children.OfType<ToggleButton>()))
        {
            toggle.IsEnabled = !running;
            toggle.Opacity = running ? 0.45 : 1;
            toggle.ToolTip = running ? "任务结束后可修改" : null;
        }

        RefreshSegments(state);
        RefreshLastRun(state);
    }

    private void RefreshSegments(AppState state)
    {
        if (state.ChainLength > 1)
        {
            var index = Math.Clamp(state.ChainIndex, 0, state.ChainLength);
            SegmentDetail.Text = state.TaskRunning
                ? $"第 {index + 1} 段／共 {state.ChainLength} 段 · {UiText.RunStatus(state.ChainStatus)}"
                : $"共 {state.ChainLength} 段 · {UiText.RunStatus(state.ChainStatus)}";
            SegmentBar.Visibility = Visibility.Visible;
            SegmentFill.Width = Math.Max(0, SegmentBar.ActualWidth * index / (double)state.ChainLength);
        }
        else if (state.TaskRunning)
        {
            SegmentDetail.Text = $"正在运行：{UiText.TaskName(state.RunningTask)}";
            SegmentBar.Visibility = Visibility.Collapsed;
        }
        else
        {
            SegmentDetail.Text = "还没有开始";
            SegmentBar.Visibility = Visibility.Collapsed;
        }
    }

    private void RefreshLastRun(AppState state)
    {
        if (string.IsNullOrEmpty(state.LastTask))
        {
            LastRunText.Text = "还没有运行记录";
            return;
        }

        var segments = state.ChainLength > 1 ? $"{state.ChainLength} 段" : "1 段";
        var reason = UiText.FailReason(state.LastReason);
        LastRunText.Text = string.IsNullOrEmpty(reason)
            ? $"{UiText.TaskName(state.LastTask)} · {UiText.RunStatus(state.LastStatus)} · {segments}"
            : $"{UiText.TaskName(state.LastTask)} · {UiText.RunStatus(state.LastStatus)} · {segments} · {reason}";
    }

    // ===== 动作 =====

    private async void OnRunClicked(object sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        if (_host.State.TaskRunning)
        {
            // 停止永远可点：先取消任务再停采集，最后抬起按键（后台保证）。
            _stopping = true;
            Refresh();
            await _host.SendCommandAsync(Methods.Stop);
            return;
        }

        await RunSelectedAsync();
    }

    private async Task RunSelectedAsync()
    {
        if (_host is null) return;
        var args = TaskCards.BuildStart(_selectedKey, _host.Settings);
        if (args is null)
        {
            _host.Append("至少选择一段");
            return;
        }

        await _host.SendCommandAsync(Methods.StartTask, args);
    }

    private async void OnPauseClicked(object sender, RoutedEventArgs e)
    {
        if (_host is null || !_host.State.TaskRunning) return;
        await _host.SendCommandAsync(_host.State.Paused ? Methods.Resume : Methods.Pause);
    }

    private void OnRestoreClicked(object sender, RoutedEventArgs e) => RestoreConfirm.Visibility = Visibility.Visible;

    private void OnRestoreCancelled(object sender, RoutedEventArgs e) => RestoreConfirm.Visibility = Visibility.Collapsed;

    private void OnRestoreConfirmed(object sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        _host.Settings.RestoreTaskDefaults();
        _host.Settings.Save();
        RestoreConfirm.Visibility = Visibility.Collapsed;
        BuildSwitches();
        Refresh();
        _host.Append("任务页开关已恢复默认");
    }

    private void OnLastRunClicked(object sender, RoutedEventArgs e) => _host?.Navigate("overview");
}
