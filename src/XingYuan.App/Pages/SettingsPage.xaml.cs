using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using XingYuan.Core.Ipc;

namespace XingYuan.App.Pages;

/// <summary>
/// 设置与诊断：左栏采集设置 / 诊断 / 运行台账，右栏健康摘要。
/// 四项采集设置写入本地设置文件；采集在跑且任务空闲时立即通过 SetConfig 生效。
/// 界面上显示的"生效值"以服务回报为准，本地只是"下次想用的值"。
/// </summary>
public partial class SettingsPage : UserControl
{
    private MainWindow? _host;
    private readonly Dictionary<string, ToggleButton> _modeButtons = new();
    private readonly Dictionary<string, ToggleButton> _formatButtons = new();
    private readonly Dictionary<string, ToggleButton> _poolButtons = new();
    private bool _exporting;

    public SettingsPage()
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
        _host.DiagnosticsExported += OnDiagnosticsExported;
        ConnectAccounts();
        BuildSegments();
        Refresh();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        _host.AppStateChanged -= Refresh;
        _host.DiagnosticsExported -= OnDiagnosticsExported;
        DisconnectAccounts();
    }

    // ===== 分段控件 =====

    private void BuildSegments()
    {
        if (_host is null) return;
        var settings = _host.Settings;

        ModePanel.Children.Clear();
        _modeButtons.Clear();
        AddSegment(ModePanel, _modeButtons, "captureMode", "Auto", "自动", settings.CaptureMode, v => settings.CaptureMode = v);
        AddSegment(ModePanel, _modeButtons, "captureMode", "Wgc", "窗口采集", settings.CaptureMode, v => settings.CaptureMode = v);
        AddSegment(ModePanel, _modeButtons, "captureMode", "BitBlt", "屏幕采集", settings.CaptureMode, v => settings.CaptureMode = v);

        FormatPanel.Children.Clear();
        _formatButtons.Clear();
        AddSegment(FormatPanel, _formatButtons, "outputFormat", "Bgr24", "二十四位", settings.OutputFormat, v => settings.OutputFormat = v);
        AddSegment(FormatPanel, _formatButtons, "outputFormat", "Bgra32", "三十二位", settings.OutputFormat, v => settings.OutputFormat = v);

        PoolPanel.Children.Clear();
        _poolButtons.Clear();
        foreach (var size in new[] { 2, 3, 4 })
        {
            AddSegment(PoolPanel, _poolButtons, "framePoolSize", size.ToString(), $"{size}",
                settings.FramePoolSize.ToString(), _ => settings.FramePoolSize = size);
        }
    }

    private void AddSegment(Panel panel, Dictionary<string, ToggleButton> map, string patchKey, string key, string title,
        string current, Action<string> apply)
    {
        var button = new ToggleButton
        {
            Content = title,
            Style = (Style)FindResource("SegmentButton"),
            IsChecked = key == current,
            Margin = new Thickness(0, 0, 8, 0),
        };
        button.Click += async (_, _) =>
        {
            apply(key);
            _host?.Settings.Save();
            var value = patchKey == "framePoolSize" ? JsonValue.Create(int.Parse(key)) : JsonValue.Create(key);
            await ApplyAsync(new JsonObject { [patchKey] = value }, "已生效");
        };
        map[key] = button;
        panel.Children.Add(button);
    }

    // ===== 生效 =====

    private async Task ApplyAsync(JsonObject patch, string okText)
    {
        if (_host is null) return;
        _host.Settings.Save();

        if (!_host.IsStarted)
        {
            SaveHint.Text = "已保存，下次启动服务后生效";
            Refresh();
            return;
        }

        var reply = await _host.RequestAsync(Methods.SetConfig, patch, TimeSpan.FromSeconds(5));
        if (reply is null)
        {
            SaveHint.Text = "服务没有回包，设置未确认生效";
        }
        else if (reply.Error is not null)
        {
            // 采集没在跑时 SetConfig 必然被拒：这不是"改错了"，只是现在没法立即生效。
            SaveHint.Text = reply.Error.Contains("capture-not-running")
                ? "已保存，下次开始任务生效"
                : UiText.FailReason(reply.Error);
        }
        else
        {
            SaveHint.Text = okText;
            ApplyReply(reply.Data);
        }

        Refresh();
    }

    private void ApplyReply(JsonNode? data)
    {
        if (_host is null || data is null) return;
        var state = _host.State;
        if (Int(data, "targetFps") is { } fps && fps > 0) state.TargetFps = fps;
        if (Text(data, "captureMode") is { Length: > 0 } mode) state.CaptureMode = UiText.CaptureMode(mode);
        if (Text(data, "outputFormat") is { Length: > 0 } format) state.OutputFormat = format;
        if (Int(data, "framePoolSize") is { } pool && pool > 0) state.FramePoolSize = pool;
        if (Text(data, "captureFallback") is { } fallback) state.CaptureFallback = fallback;
    }

    private static string? Text(JsonNode? data, string key)
        => data?[key]?.ToString() is { Length: > 0 } text ? text : null;

    private static int? Int(JsonNode? data, string key)
        => int.TryParse(data?[key]?.ToString(), out var value) ? value : null;

    // ===== 刷新 =====

    private void Refresh()
    {
        if (_host is null) return;
        var state = _host.State;
        var settings = _host.Settings;
        var running = state.TaskRunning;

        if (!FpsBox.IsKeyboardFocusWithin) FpsBox.Text = settings.TargetFps.ToString();
        FpsBox.IsEnabled = true;

        // 采集方式运行中只读；像素格式与帧池空闲可改。
        foreach (var button in _modeButtons.Values) button.IsEnabled = !running;
        foreach (var button in _formatButtons.Values) button.IsEnabled = !running;
        foreach (var button in _poolButtons.Values) button.IsEnabled = !running;

        SetChecked(_modeButtons, settings.CaptureMode);
        SetChecked(_formatButtons, settings.OutputFormat);
        SetChecked(_poolButtons, settings.FramePoolSize.ToString());

        RegionText.Text = string.IsNullOrEmpty(state.FrameSize) ? "全屏" : $"当前画面 {state.FrameSize}";
        // 恢复全屏只在"采集在跑且任务空闲"时可点。
        RestoreFullButton.IsEnabled = state.HasFrames && !running;

        ExportButton.IsEnabled = _host.IsStarted && !_exporting;
        ExportButton.Content = _exporting ? UiText.Packaging : UiText.ExportDiagnostics;
        SelfCheckButton.IsEnabled = _host.IsStarted && !running;

        StoreKindText.Text = $"存储方式 {UiText.StoreKind(state.RunStore)}";
        StorePathText.Text = string.IsNullOrEmpty(state.RunStorePath) ? "路径 --" : $"路径 {state.RunStorePath}";
        StoreFallbackText.Text = string.IsNullOrEmpty(state.StorageFallback)
            ? "未降级"
            : $"已降级：{UiText.FailReason(state.StorageFallback)}";

        HealthFrame.Text = string.IsNullOrEmpty(state.FrameSize) ? "画面尺寸 --" : $"画面尺寸 {state.FrameSize}";
        HealthAspect.Text = state.AspectOk ? "画面比例 标准" : "画面比例 不标准";
        HealthFps.Text = state.Fps > 0 ? $"实际帧率 {state.Fps:F1}" : "实际帧率 --";
        HealthDrop.Text = $"累计丢帧 {state.Dropped}";
        HealthMode.Text = $"当前采集方式 {state.CaptureMode}";
        HealthFallback.Text = string.IsNullOrEmpty(state.CaptureFallback)
            ? "降级原因 无"
            : $"降级原因 {UiText.FailReason(state.CaptureFallback)}";
        HealthCost.Text = state.CopyMs is { } cost ? $"单帧耗时 {cost:F1} 毫秒" : "单帧耗时 --";

        // 比例不标准或发生降级时用黄色提示条，不伪装成正常。
        var warn = !state.AspectOk || !string.IsNullOrEmpty(state.CaptureFallback) || !string.IsNullOrEmpty(state.CaptureError);
        HealthBanner.Visibility = warn ? Visibility.Visible : Visibility.Collapsed;
        if (warn)
        {
            HealthBannerText.Text = !state.AspectOk
                ? "画面比例不标准，识别可能不稳。"
                : $"采集发生降级：{UiText.FailReason(state.CaptureFallback ?? state.CaptureError)}";
        }

        RefreshVersionAndUpdate(state);
    }

    private static void SetChecked(Dictionary<string, ToggleButton> map, string key)
    {
        foreach (var (name, button) in map) button.IsChecked = name == key;
    }

    // ===== 动作 =====

    private async void OnFpsCommitted(object sender, RoutedEventArgs e) => await CommitFpsAsync();

    private async void OnFpsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await CommitFpsAsync();
    }

    private async Task CommitFpsAsync()
    {
        if (_host is null) return;
        if (!int.TryParse(FpsBox.Text.Trim(), out var fps) || fps is < 1 or > 120)
        {
            SaveHint.Text = "帧率要在 1–120 之间，已改回上一次的值";
            FpsBox.Text = _host.Settings.TargetFps.ToString();
            return;
        }

        if (fps == _host.Settings.TargetFps) return;
        _host.Settings.TargetFps = fps;
        await ApplyAsync(new JsonObject { ["targetFps"] = fps }, "已生效");
    }

    private async void OnRestoreFullClicked(object sender, RoutedEventArgs e)
    {
        // 区域不写入设置文件，只能临时恢复全屏。
        await ApplyAsync(new JsonObject { ["region"] = null }, "已恢复全屏");
    }

    private async void OnExportClicked(object sender, RoutedEventArgs e)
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
        DiagResult.Text =
            $"诊断包已生成：{result.Path}（{result.Bytes / 1024.0 / 1024.0:F1}MB，帧样本 {result.Frames}，步骤样本 {result.Steps}）";
    }

    private void OnOpenFolderClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            System.IO.Directory.CreateDirectory(MainWindow.DataFolder);
            System.Diagnostics.Process.Start("explorer.exe", MainWindow.DataFolder);
        }
        catch (Exception ex)
        {
            _host?.Append($"打开数据目录失败：{ex.Message}");
        }
    }

    private async void OnSelfCheckClicked(object sender, RoutedEventArgs e)
    {
        if (_host is null || !_host.IsStarted) return;
        DiagResult.Text = "采集自检已启动，结果看总览的运行日志与上次运行。";
        await _host.SendCommandAsync(Methods.StartTask, new JsonObject { ["taskId"] = "capture.smoke" });
    }
}
