using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using XingYuan.Core.Ipc;

namespace XingYuan.App.Pages;

/// <summary>
/// 总览（首页）：指标、上次运行、可续运行、存储降级黄条、运行日志。
/// 只读 <see cref="MainWindow.State"/> 并订阅事件；自己不发指令以外的业务逻辑。
/// </summary>
public partial class OverviewPage : UserControl
{
    private MainWindow? _host;
    private ScrollViewer? _logScroll;
    private bool _followLog = true;
    private string? _resumeRunId;
    private string? _resumeTaskId;
    private bool _exporting;

    // 长时间挂机时日志会一直加：只保留最近 1500 行，超出整块裁掉前 500 行。
    private const int MaxLogLines = 1500;
    private const int KeepLogLines = 1000;

    public OverviewPage()
    {
        InitializeComponent();
        // 横幅、指标卡副说明、可续运行说明的静态文案统一走 UiText，页面里不重复写长句。
        HeroEyebrowText.Text = UiText.HeroEyebrow;
        HeroTitleText.Text = UiText.HeroTitle;
        HeroLeadText.Text = UiText.HeroLead;
        WorkerHintText.Text = UiText.MetricHintWorker;
        FpsHintText.Text = UiText.MetricHintFps;
        DropHintText.Text = UiText.MetricHintDrop;
        ModeHintText.Text = UiText.MetricHintMode;
        ResumableEmpty.Text = UiText.ResumableEmpty;
        ResumableNoteText.Text = UiText.ResumableNote;
        // 日志自动跟随：模板里的滚动条要等加载后才有，所以延迟取一次 PART_ContentHost。
        LogBox.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnLogScrollChanged));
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
        _host.LogAppended += AppendLog;
        _host.ClearLogRequested += ClearLog;
        _host.DiagnosticsExported += OnDiagnosticsExported;
        _logScroll = LogBox.Template?.FindName("PART_ContentHost", LogBox) as ScrollViewer;
        FitPageToViewport();
        Refresh();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        _host.AppStateChanged -= Refresh;
        _host.LogAppended -= AppendLog;
        _host.ClearLogRequested -= ClearLog;
        _host.DiagnosticsExported -= OnDiagnosticsExported;
    }

    /// <summary>
    /// 视口比内容高时把内容撑满（大窗口不留空），视口不够时整页纵向滚动
    /// （1020×640 也不会把横幅按钮或日志卡压扁、裁掉）。
    /// </summary>
    private void FitPageToViewport()
    {
        var target = Math.Max(0, PageScroll.ViewportHeight - 1);
        if (Math.Abs(PageBody.MinHeight - target) > 0.5) PageBody.MinHeight = target;
    }

    private void OnPageScrollSizeChanged(object sender, SizeChangedEventArgs e) => FitPageToViewport();

    // ===== 刷新 =====

    private void Refresh()
    {
        if (_host is null) return;
        var state = _host.State;

        WorkerStateText.Text = _host.IsStarted ? state.WorkerState : "未连接";
        FpsText.Text = state.Fps > 0 ? $"{state.Fps:F1}" : "--";
        DropText.Text = state.Dropped.ToString();
        ModeText.Text = state.CaptureMode;
        HintText.Text = _host.IsStarted
            ? state.TaskRunning
                ? $"正在运行：{UiText.TaskName(state.RunningTask)}"
                : "服务已连接，可以执行任务。"
            : "先启动服务，再执行任务。";

        RefreshLastRun(state);
        RefreshResumable(state);
        RefreshStorage(state);
        RefreshButtons(state);
        RefreshAccountsCard();
    }

    private void RefreshLastRun(AppState state)
    {
        var hasRun = !string.IsNullOrEmpty(state.LastTask);
        LastRunEmpty.Visibility = hasRun ? Visibility.Collapsed : Visibility.Visible;
        LastRunPanel.Visibility = hasRun ? Visibility.Visible : Visibility.Collapsed;
        if (!hasRun) return;

        LastRunTask.Text = UiText.TaskName(state.LastTask);
        ApplyLastRunBadge(state.LastStatus);

        var reason = UiText.FailReason(state.LastReason);
        LastRunReason.Text = reason;
        LastRunReasonRow.Visibility = string.IsNullOrEmpty(reason) ? Visibility.Collapsed : Visibility.Visible;

        // 段数单独一行，用仪表数字；链式任务才写多段。
        LastRunResult.Text = state.ChainLength > 1 ? $"{state.ChainLength} 段" : "1 段";
    }

    /// <summary>状态角标：颜色只是辅助，角标文字本身写明结论（已完成/失败/已取消）。</summary>
    private void ApplyLastRunBadge(string? status)
    {
        LastRunBadgeText.Text = UiText.RunStatus(status);
        var ok = status == "Succeeded";
        var failed = status == "Failed";
        LastRunBadge.Background = (Brush)FindResource(failed ? "ErrTintBrush" : "AccentTintBrush");
        LastRunBadge.BorderBrush = (Brush)FindResource(ok ? "BadgeBorderBrush" : failed ? "ErrBorderBrush" : "LineStrongBrush");
        LastRunBadgeText.Foreground = (Brush)FindResource(ok ? "OkBrush" : failed ? "ErrBrush" : "FaintBrush");
    }

    private void RefreshResumable(AppState state)
    {
        ResumableList.Children.Clear();
        ResumableEmpty.Visibility = state.Resumable.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        // 选中的那条如果已经不在列表里（跑完了/被清掉），就把"继续上次"退回未填状态。
        if (_resumeRunId is not null && state.Resumable.All(r => r.RunId != _resumeRunId))
        {
            _resumeRunId = null;
            _resumeTaskId = null;
            ResumeButtonText.Text = UiText.ResumeLast;
        }

        foreach (var run in state.Resumable.Take(5))
        {
            var selected = run.RunId == _resumeRunId;
            var card = new Border
            {
                Style = (Style)FindResource("ListCard"),
                Margin = new Thickness(0, 0, 0, 6),
                Cursor = Cursors.Hand,
                BorderBrush = (Brush)FindResource(selected ? "AccentBorderBrush" : "LineBrush"),
                Background = (Brush)FindResource(selected ? "AccentTintBrush" : "CardAltBrush"),
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var panel = new StackPanel();
            panel.Children.Add(new TextBlock
            {
                Text = $"{UiText.TaskName(run.TaskId)} · {UiText.RunStatus(run.Status)}",
                Style = (Style)FindResource("SectionTitle"),
            });
            var detail = string.IsNullOrEmpty(UiText.FailReason(run.Error))
                ? $"已完成 {run.DoneSteps} 步"
                : $"{UiText.FailReason(run.Error)} · 已完成 {run.DoneSteps} 步";
            panel.Children.Add(new TextBlock
            {
                Text = detail,
                Style = (Style)FindResource("FieldLabel"),
                Margin = new Thickness(0, 2, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            });
            Grid.SetColumn(panel, 0);
            grid.Children.Add(panel);

            // 行右侧的「继续上次」：和"点这一行"走同一个方法，只填好按钮，不自己发指令。
            var captured = run;
            var resume = new Button
            {
                Content = UiText.ResumeLast,
                Style = (Style)FindResource("GhostButton"),
                Height = 28,
                Padding = new Thickness(12, 0, 12, 0),
                FontSize = 11,
                Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            resume.Click += (_, _) => SelectResumable(captured);
            Grid.SetColumn(resume, 1);
            grid.Children.Add(resume);

            card.Child = grid;
            card.MouseLeftButtonUp += (_, _) => SelectResumable(captured);
            ResumableList.Children.Add(card);
        }
    }

    private void SelectResumable(ResumableRun run)
    {
        // 点一条只填好「继续上次」，不自动执行（方案 7.2）。
        _resumeRunId = run.RunId;
        _resumeTaskId = run.TaskId;
        ResumeButtonText.Text = $"{UiText.ResumeLast} · {UiText.TaskName(run.TaskId)}";
        _host?.Append($"已填好「继续上次」：{UiText.TaskName(run.TaskId)}（{run.RunId}），点按钮才会执行");
        if (_host is not null) Refresh();
    }

    private void RefreshStorage(AppState state)
    {
        var degraded = !string.IsNullOrEmpty(state.StorageFallback);
        StorageBanner.Visibility = degraded ? Visibility.Visible : Visibility.Collapsed;
        if (!degraded) return;

        StorageBannerText.Text = string.IsNullOrEmpty(state.RunStorePath)
            ? $"原因：{UiText.FailReason(state.StorageFallback)}"
            : $"原因：{UiText.FailReason(state.StorageFallback)}；当前位置：{state.RunStorePath}";
    }

    private void RefreshButtons(AppState state)
    {
        StartButtonText.Text = _host!.IsConnecting
            ? "连接中…"
            : _host.IsStarted ? UiText.RestartService : UiText.StartService;
        StartButton.IsEnabled = !_host.IsConnecting;

        // 已有任务在运行时不再起第二个；停止永远可点。
        SmokeButton.IsEnabled = _host.IsStarted && !state.TaskRunning;
        StopButton.IsEnabled = _host.IsStarted;
        DiagnosticsButton.IsEnabled = _host.IsStarted && !_exporting;
        DiagnosticsButton.Content = _exporting ? UiText.Packaging : UiText.ExportDiagnostics;
        ResumeButton.IsEnabled = _host.IsStarted && !state.TaskRunning && _resumeRunId is not null;
    }

    /// <summary>
    /// 后台观察卡（3-6）：当前档案、可用能力、帧龄、切换失败原因。
    /// 判据全部来自 MainWindow 的会话快照与 Capability，页面不自己重算一遍。
    /// </summary>
    private void RefreshAccountsCard()
    {
        if (_host is null) return;
        var snapshot = _host.AccountSnapshot;
        var label = snapshot is null ? null : _host.Accounts?.Find(snapshot.AccountId)?.Label;
        AccountText.Text = snapshot is null
            ? "--"
            : $"{label ?? snapshot.AccountId} · 服区 {snapshot.RegionId} · 代次 #{snapshot.Generation}";

        var capability = _host.Capability;
        var kind = capability.Kind switch
        {
            XingYuan.Core.Hosting.CapabilityKind.Foreground => "前台执行",
            XingYuan.Core.Hosting.CapabilityKind.BackgroundObserve => "后台观察",
            _ => "采集不可用",
        };
        CapabilityText.Text = kind;
        CapabilityLine.Text = $"{kind}：{CapabilityNote(capability.Kind)}";

        // 帧本身没有时间戳，App 侧只能用「最近一次心跳有多久」当帧龄，过期判据同看门狗的 3 秒口径。
        var age = _host.HeartbeatAgeSeconds;
        FrameAgeText.Text = _host.IsStarted
            ? $"{age:F1} 秒 · {(age <= 3 ? "新鲜" : "已过期")}"
            : "-- · 服务未连接";

        AccountSwitchWarn.Visibility = Visibility.Collapsed;
        if (snapshot is { State: XingYuan.Core.Hosting.AccountSessionState.Failed })
        {
            AccountSwitchWarn.Visibility = Visibility.Visible;
            AccountSwitchWarn.Text =
                $"上次切换失败：{MainWindow.AccountReason(snapshot.Reason)}；在设置页点「切换到该档案」会先恢复再重试";
        }
    }

    private static string CapabilityNote(XingYuan.Core.Hosting.CapabilityKind kind) => kind switch
    {
        XingYuan.Core.Hosting.CapabilityKind.Foreground => "窗口在前台且帧是新的，可以发键鼠",
        XingYuan.Core.Hosting.CapabilityKind.BackgroundObserve => "窗口不在前台，只看不发键",
        _ => "没有窗口或没有帧",
    };

    // ===== 日志 =====

    private void AppendLog(string line)
    {
        // 裁剪一次的成本远小于每行都判断，所以超限才整块裁。
        if (LogBox.LineCount > MaxLogLines)
        {
            var lines = LogBox.Text.Split('\n');
            LogBox.Text = string.Join('\n', lines.Skip(MaxLogLines - KeepLogLines));
            LogBox.CaretIndex = LogBox.Text.Length;
        }

        LogBox.AppendText($"{DateTime.Now:HH:mm:ss}  {line}{Environment.NewLine}");
        LogCountText.Text = $"共 {LogBox.LineCount} 行";
        LogEmptyHint.Visibility = Visibility.Collapsed;
        // 只有"自动跟随"开着才拽到底部；用户往上翻看旧日志时不该被新行顶走。
        if (_followLog) _logScroll?.ScrollToEnd();
    }

    private void ClearLog()
    {
        LogBox.Clear();
        LogCountText.Text = "共 0 行";
        LogEmptyHint.Visibility = Visibility.Visible;
    }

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

    private void OnCopyLogClicked(object sender, RoutedEventArgs e)
    {
        if (LogBox.Text.Length == 0) return;
        try
        {
            Clipboard.SetText(LogBox.Text);
            _host?.Append("全部日志已复制到剪贴板");
        }
        catch (Exception ex)
        {
            _host?.Append($"复制失败：{ex.Message}");
        }
    }

    private void OnClearLogClicked(object sender, RoutedEventArgs e) => ClearLog();

    // ===== 主操作区 =====

    private async void OnStartClicked(object sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        if (_host.IsStarted)
        {
            await _host.RestartWorkerAsync();
        }
        else
        {
            await _host.StartWorkerAsync();
        }
    }

    private async void OnSmokeClicked(object sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        if (!_host.IsStarted)
        {
            _host.Append("先启动服务");
            return;
        }

        await _host.SendCommandAsync(Methods.StartTask, new JsonObject { ["taskId"] = "capture.smoke" });
    }

    private async void OnStopClicked(object sender, RoutedEventArgs e)
    {
        if (_host is null || !_host.IsStarted) return;
        await _host.SendCommandAsync(Methods.Stop);
    }

    private async void OnDiagnosticsClicked(object sender, RoutedEventArgs e)
    {
        if (_host is null || !_host.IsStarted) return;
        _exporting = true;
        Refresh();
        try
        {
            await _host.ExportDiagnosticsAsync();
        }
        finally
        {
            _exporting = false;
            Refresh();
        }
    }

    private void OnDiagnosticsExported(MainWindow.DiagnosticsResult result)
    {
        HintText.Text = $"诊断包已生成（{result.Bytes / 1024.0 / 1024.0:F1}MB，帧样本 {result.Frames}，步骤样本 {result.Steps}）";
        try
        {
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{result.Path}\"");
        }
        catch (Exception ex)
        {
            _host?.Append($"打开目录失败：{ex.Message}");
        }
    }

    private async void OnResumeClicked(object sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        if (!_host.IsStarted || _resumeRunId is null || _resumeTaskId is null)
        {
            _host.Append("没有可续的运行");
            return;
        }

        _host.Append($"继续上次：{UiText.TaskName(_resumeTaskId)}（{_resumeRunId}）");
        await _host.SendCommandAsync(Methods.StartTask, new JsonObject
        {
            ["taskId"] = _resumeTaskId,
            ["resumeFrom"] = _resumeRunId,
        });
    }
}
