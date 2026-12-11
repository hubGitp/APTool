using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using XingYuan.Core.Hosting;
using XingYuan.Core.Ipc;

namespace XingYuan.App;

/// <summary>
/// 顶栏合并胶囊（游戏窗口 + 采集方式）与主按钮「启动游戏 + 服务」：交互对齐 ok-ap。
/// 窗口枚举、截图、启动游戏都在 App 侧本地做；窗口选择经 SetGameWindow 交给 Worker，
/// 截图方式四选与设置页共用同一份本地设置（Settings.CaptureMode）。
/// 这里只做「界面 + 本机动作」——采集与任务仍在 Worker。
/// </summary>
public partial class MainWindow
{

    private const int HotkeyIdLaunchGame = 1;

    /// <summary>游戏进程名单。与 Worker 的 GameWindowFinder.ProcessNames 同一份（那边是权威）。</summary>
    private static readonly string[] GameProcessNames = { "AzurPromilia.exe", "AZUPRO_JP.exe" };

    /// <summary>一条可选的游戏窗口：顶层可见窗口 + 进程名 + 标题。</summary>
    private sealed record GameWindowItem(nint Hwnd, string Title, string ProcessName);

    private readonly List<GameWindowItem> _gameWindows = new();
    private bool _gameWindowPopupSyncing;   // 刷新下拉时抑制 SelectionChanged 回环
    private bool _gameModeSyncing;          // 同步单选卡时抑制 Checked 回环
    private bool _gameWindowApplied;        // 服务启动后是否已补发过本地保存的窗口选择

    // ===== 生命周期 =====

    /// <summary>ctor 里调用：接线事件与初始文案。单选卡与下拉的同步放在弹层每次打开时做。</summary>
    private void InitializeGameWindow()
    {
        AppStateChanged += OnGameStateChangedForWindow;
        GamePopupProcessHint.Text = string.Join(", ", GameProcessNames);
        UpdateGamePill();
    }

    /// <summary>服务启动后补发本地保存的窗口选择（只发一次；失败可在弹层里重选重发）。</summary>
    private async void OnGameStateChangedForWindow()
    {
        if (!IsStarted || _gameWindowApplied || Settings.GameWindowHwnd == 0) return;
        _gameWindowApplied = true;
        await SendGameWindowAsync((nint)Settings.GameWindowHwnd);
    }

    // ===== 顶栏胶囊渲染（UpdateChrome 调这里） =====

    /// <summary>
    /// 合并胶囊：主行「进程名 + 连接状态」、圆点颜色、采集方式短标签 chip。
    /// 弹层头部的状态徽章同源刷新（控件常驻，弹层关着也能改文字）。
    /// </summary>
    private void UpdateGamePill()
    {
        var process = string.IsNullOrEmpty(State.GameProcess) ? GameProcessNames[0] : State.GameProcess!;
        if (State.GameFound)
        {
            GameText.Text = State.GameWindowSelected
                ? $"{process} 已连接（已指定窗口）"
                : $"{process} 已连接";
            GameDot.Fill = (Brush)FindResource("OkBrush");
        }
        else
        {
            GameText.Text = $"{process} 未找到";
            GameDot.Fill = (Brush)FindResource(IsStarted ? "WaitBrush" : "FaintBrush");
        }

        // chip 只放短标签；「运行中只读」的提示在弹层单选卡与设置页里。
        var mode = UiText.CaptureModeShort(State.CaptureMode);
        ModeText.Text = mode == "--" ? "采集方式 --" : $"采集方式 {mode}";

        var connected = State.GameFound;
        GamePopupStateText.Text = connected ? "已连接" : "已断开";
        GamePopupStateText.Foreground = (Brush)FindResource(connected ? "OkBrush" : "DimBrush");
        GamePopupStateBadge.Background = (Brush)FindResource(connected ? "BadgeBgBrush" : "GlassBrush");
        GamePopupStateBadge.BorderBrush = (Brush)FindResource(connected ? "BadgeBorderBrush" : "LineBrush");
    }

    // ===== 弹层开关 =====

    private void OnGameWindowButtonClicked(object sender, RoutedEventArgs e) =>
        GameWindowPopup.IsOpen = !GameWindowPopup.IsOpen;

    private void OnGamePopupCloseClicked(object sender, RoutedEventArgs e) => GameWindowPopup.IsOpen = false;

    private void OnGamePopupOpened(object sender, EventArgs e)
    {
        UpdateGamePill();
        SyncCaptureModeRadios();
        GameOverlayToggle.IsChecked = _overlay.IsShown;
        RefreshGameWindows();
    }

    private void OnGamePopupClosed(object sender, EventArgs e)
    {
        // StaysOpen=False：点外面自动关，无需清理。
    }

    // ===== 窗口枚举与选择 =====

    private void OnGamePopupRefreshClicked(object sender, RoutedEventArgs e) => RefreshGameWindows();

    private void RefreshGameWindows()
    {
        _gameWindows.Clear();
        _gameWindows.AddRange(EnumerateGameWindows());

        _gameWindowPopupSyncing = true;
        try
        {
            GameWindowCombo.Items.Clear();
            if (_gameWindows.Count == 0)
            {
                GameWindowCombo.Items.Add("未找到游戏窗口（点刷新重试）");
                GameWindowCombo.SelectedIndex = 0;
                GameWindowCombo.IsEnabled = false;
            }
            else
            {
                GameWindowCombo.IsEnabled = true;
                foreach (var window in _gameWindows)
                {
                    GameWindowCombo.Items.Add($"{window.ProcessName}  ·  {window.Title}");
                }

                // 回显本地保存的指定窗口；没存过就空着（让用户明确选，不替他做主）。
                var saved = Settings.GameWindowHwnd;
                var index = saved != 0 ? _gameWindows.FindIndex(w => w.Hwnd.ToInt64() == saved) : -1;
                GameWindowCombo.SelectedIndex = index;
            }
        }
        finally
        {
            _gameWindowPopupSyncing = false;
        }
    }

    private void OnGameWindowComboSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_gameWindowPopupSyncing) return;
        var index = GameWindowCombo.SelectedIndex;
        if (index < 0 || index >= _gameWindows.Count) return;
        ApplyGameWindow(_gameWindows[index]);
    }

    /// <summary>选定窗口：先存本地（下次启动服务自动补发），服务在跑就立即下发。</summary>
    private async void ApplyGameWindow(GameWindowItem window)
    {
        Settings.GameWindowHwnd = window.Hwnd.ToInt64();
        Settings.GameWindowTitle = window.Title;
        Settings.Save();

        if (!IsStarted)
        {
            Append($"已记住游戏窗口（{window.Title}），启动服务后自动应用。");
            return;
        }

        await SendGameWindowAsync(window.Hwnd);
    }

    private async Task SendGameWindowAsync(nint hwnd)
    {
        var reply = await RequestAsync(Methods.SetGameWindow,
            new JsonObject { ["hwnd"] = hwnd.ToInt64().ToString("X") }, TimeSpan.FromSeconds(5));
        if (reply is null)
        {
            Append("设置游戏窗口没有回包，未确认生效。");
        }
        else if (reply.Error is not null)
        {
            Append($"设置游戏窗口被拒：{GameWindowError(reply.Error)}");
        }
        else
        {
            var title = reply.Data?["title"]?.ToString();
            Append($"已指定游戏窗口：{(string.IsNullOrEmpty(title) ? $"0x{hwnd.ToInt64():X}" : title)}");
        }
    }

    private static string GameWindowError(string error) => error switch
    {
        "window-not-found" => "窗口不存在或已关闭，刷新后再选",
        "not-game-process" => "该窗口不属于游戏进程",
        _ => UiText.FailReason(error),
    };

    /// <summary>枚举两个游戏进程的可见顶层窗口。与 Worker 的 GameWindowFinder 同口径（那边是权威）。</summary>
    private static List<GameWindowItem> EnumerateGameWindows()
    {
        var windows = new List<GameWindowItem>();
        var processNames = new Dictionary<uint, string>();
        NativeMethods.EnumWindows((hWnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hWnd)) return true;

            NativeMethods.GetWindowThreadProcessId(hWnd, out var pid);
            if (pid == 0) return true;

            if (!processNames.TryGetValue(pid, out var name))
            {
                try { name = Process.GetProcessById((int)pid).ProcessName; }
                catch { name = string.Empty; }
                processNames[pid] = name;
            }

            if (name.Length == 0 || !IsGameProcess(name)) return true;

            var title = new StringBuilder(256);
            NativeMethods.GetWindowText(hWnd, title, title.Capacity);
            if (title.Length == 0) return true;

            windows.Add(new GameWindowItem(hWnd, title.ToString(), $"{name}.exe"));
            return true;
        }, 0);
        return windows;
    }

    private static bool IsGameProcess(string processName) =>
        GameProcessNames.Any(expected =>
            string.Equals(expected, $"{processName}.exe", StringComparison.OrdinalIgnoreCase));

    // ===== 启动游戏 + 服务（顶栏主按钮 + F9 热键） =====

    /// <summary>F9 与顶栏主按钮的「启动」分支同一动作：需要就先开游戏，再保证服务在跑。</summary>
    private void OnLaunchHotkey() => _ = StartGameAndServiceAsync();

    /// <summary>
    /// 启动游戏并拉起服务（顶栏主按钮与 F9 共用）：游戏已在运行就切前台、不重复启动；
    /// 没配路径先选一次并存本地。收尾一定保证服务在跑——这是 ok-ap「点启动 = 准备开跑」的口径。
    /// </summary>
    private async Task StartGameAndServiceAsync()
    {
        try
        {
            if (!TryFocusExistingGame())
            {
                var path = Settings.GamePath;
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    path = PickGameExe();
                    if (path is null)
                    {
                        Append("启动游戏取消：未选择游戏主程序。");
                        return;
                    }

                    Settings.GamePath = path;
                    Settings.Save();
                }

                Append($"启动游戏：{path}");
                using var process = Process.Start(new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(path) is { Length: > 0 } dir ? dir : AppData,
                });
            }

            // 游戏已在跑（或刚拉起来）都要把服务补齐：合并成一个按钮就靠这一句成立。
            if (!IsStarted)
            {
                await StartWorkerAsync();
            }
        }
        catch (Exception ex)
        {
            Append($"启动游戏失败：{ex.Message}");
        }
    }

    /// <summary>游戏已在运行：切前台并返回 true，不重复启动。</summary>
    private bool TryFocusExistingGame()
    {
        var windows = EnumerateGameWindows();
        if (windows.Count == 0) return false;

        try
        {
            var target = windows[0];
            if (NativeMethods.IsIconic(target.Hwnd)) _ = NativeMethods.ShowWindow(target.Hwnd, NativeMethods.SwRestore);
            _ = NativeMethods.SetForegroundWindow(target.Hwnd);
            Append($"游戏已在运行（{target.Title}），已切到前台。");
        }
        catch
        {
            // 切前台失败不算错：至少不重复启动。
        }

        return true;
    }

    private string? PickGameExe()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择游戏主程序",
            Filter = "游戏主程序 (AzurPromilia.exe, AZUPRO_JP.exe)|AzurPromilia.exe;AZUPRO_JP.exe|可执行文件 (*.exe)|*.exe",
            CheckFileExists = true,
        };
        var dir = Path.GetDirectoryName(Settings.GamePath);
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) dialog.InitialDirectory = dir;
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    // ===== F9 热键（App 侧唯一热键） =====

    private void RegisterLaunchHotkey()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0) _ = NativeMethods.RegisterHotKey(hwnd, HotkeyIdLaunchGame, 0, NativeMethods.VkF9);
        }
        catch
        {
            // 注册失败不挡启动：按钮仍是入口。
        }
    }

    private void UnregisterLaunchHotkey()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0) _ = NativeMethods.UnregisterHotKey(hwnd, HotkeyIdLaunchGame);
        }
        catch
        {
            // 退出路径不抛异常。
        }
    }

    // ===== 截图（PrintWindow + PNG，对齐 ok-ap 的 RenderFull 思路） =====

    private void OnGamePopupScreenshotClicked(object sender, RoutedEventArgs e) => CaptureGameScreenshot();

    private void CaptureGameScreenshot()
    {
        var target = ResolveScreenshotTarget();
        if (target is null)
        {
            Append("截图失败：没找到游戏窗口（先在弹层里刷新并选择）。");
            return;
        }

        try
        {
            var path = CaptureWindowToPng(target.Hwnd);
            Append($"已截图：{path}");
        }
        catch (Exception ex)
        {
            Append($"截图失败：{ex.Message}");
        }
    }

    /// <summary>截图目标：弹层当前选择 &gt; 本地保存的指定窗口 &gt; 枚举到的第一个。</summary>
    private GameWindowItem? ResolveScreenshotTarget()
    {
        if (GameWindowPopup.IsOpen && GameWindowCombo.SelectedIndex is int index && index >= 0 && index < _gameWindows.Count)
        {
            return _gameWindows[index];
        }

        var saved = Settings.GameWindowHwnd;
        if (saved != 0)
        {
            var match = EnumerateGameWindows().FirstOrDefault(w => w.Hwnd.ToInt64() == saved);
            if (match is not null) return match;
        }

        return EnumerateGameWindows().FirstOrDefault();
    }

    private string CaptureWindowToPng(nint hwnd)
    {
        if (!NativeMethods.GetClientRect(hwnd, out var client)) throw new InvalidOperationException("取客户区失败");
        var width = client.Right - client.Left;
        var height = client.Bottom - client.Top;
        if (width <= 0 || height <= 0) throw new InvalidOperationException("客户区尺寸无效");

        var info = new NativeMethods.BitmapInfo();
        info.Header.Size = Marshal.SizeOf<NativeMethods.BitmapInfoHeader>();
        info.Header.Width = width;
        info.Header.Height = -height; // 负高：自顶向下，行序与位图一致
        info.Header.Planes = 1;
        info.Header.BitCount = 32;
        info.Header.Compression = NativeMethods.BiRgb;

        nint dib = 0, memoryDc = 0, previous = 0;
        var windowDc = NativeMethods.GetDC(hwnd);
        try
        {
            memoryDc = NativeMethods.CreateCompatibleDC(windowDc);
            dib = NativeMethods.CreateDIBSection(memoryDc, ref info, NativeMethods.DibRgbColors, out var bits, 0, 0);
            if (dib == 0 || bits == 0) throw new InvalidOperationException("创建 DIB 失败");
            previous = NativeMethods.SelectObject(memoryDc, dib);

            // PW_CLIENTONLY | PW_RENDERFULLCONTENT：被遮挡也能让窗口自己重绘出内容（对齐 ok-ap 的 RenderFull）。
            if (!NativeMethods.PrintWindow(hwnd, memoryDc, NativeMethods.PwClientOnly | NativeMethods.PwRenderFullContent))
                throw new InvalidOperationException("PrintWindow 失败");

            var buffer = new byte[checked(width * height * 4)];
            Marshal.Copy(bits, buffer, 0, buffer.Length);

            // DIB 是 32bpp BGRA（alpha 字节无意义），按 Bgr32 解释即可直接编码 PNG。
            var bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr32, null);
            bitmap.Lock();
            try
            {
                Marshal.Copy(buffer, 0, bitmap.BackBuffer, buffer.Length);
                bitmap.AddDirtyRect(new Int32Rect(0, 0, width, height));
            }
            finally
            {
                bitmap.Unlock();
            }

            var directory = Path.Combine(AppData, "screenshots");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"game-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(path);
            encoder.Save(stream);
            return path;
        }
        finally
        {
            if (previous != 0 && memoryDc != 0) _ = NativeMethods.SelectObject(memoryDc, previous);
            if (dib != 0) _ = NativeMethods.DeleteObject(dib);
            if (memoryDc != 0) _ = NativeMethods.DeleteDC(memoryDc);
            if (windowDc != 0) _ = NativeMethods.ReleaseDC(hwnd, windowDc);
        }
    }

    // ===== 截图方式 / 交互方式 / 标记框 =====

    private void SyncCaptureModeRadios()
    {
        _gameModeSyncing = true;
        try
        {
            foreach (var radio in new[] { GameModeWgc, GameModeForegroundBitBlt, GameModeBitBlt, GameModeRenderFull })
            {
                radio.IsChecked = string.Equals(radio.Tag as string, Settings.CaptureMode, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            _gameModeSyncing = false;
        }
    }

    /// <summary>单选卡只改「下次想用的值」：先存本地，服务在跑就尝试立即生效（采集没在跑时下次任务生效）。</summary>
    private async void OnGameCaptureModeChecked(object sender, RoutedEventArgs e)
    {
        if (_gameModeSyncing) return;
        if (sender is not RadioButton { Tag: string mode }) return;

        Settings.CaptureMode = mode;
        Settings.Save();
        var label = UiText.CaptureModeShort(mode);

        if (!IsStarted)
        {
            Append($"截图方式已选 {label}，启动服务后生效。");
            return;
        }

        var reply = await RequestAsync(Methods.SetConfig,
            new JsonObject { ["captureMode"] = mode }, TimeSpan.FromSeconds(5));
        if (reply is null)
        {
            Append($"截图方式已选 {label}，服务没有回包，未确认生效。");
        }
        else if (reply.Error is not null)
        {
            Append(reply.Error.Contains("capture-not-running")
                ? $"截图方式已选 {label}，已保存，下次开始任务生效。"
                : $"截图方式切换被拒：{UiText.FailReason(reply.Error)}");
        }
        else
        {
            Append($"截图方式已切为 {label}。");
        }
    }

    private void OnGameOverlayToggleClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            GameOverlayToggle.IsChecked = _overlay.Toggle(_identity.RegionId);
        }
        catch (Exception ex)
        {
            GameOverlayToggle.IsChecked = false;
            Append($"标记框开关失败：{ex.Message}");
        }
    }

    // ===== 弹层底部工具行 =====

    private async void OnGamePopupExportClicked(object sender, RoutedEventArgs e) => await ExportDiagnosticsAsync();

    private void OnGamePopupOpenFolderClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(DataFolder);
            using var process = Process.Start(new ProcessStartInfo { FileName = DataFolder, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Append($"打开数据目录失败：{ex.Message}");
        }
    }

    private void OnGamePopupViewLogClicked(object sender, RoutedEventArgs e)
    {
        GameWindowPopup.IsOpen = false;
        Navigate("overview");
    }

    // ===== 本文件的 Win32（收拢一处，避免散进 Shell/Session） =====

    private static class NativeMethods
    {
        public const int SwRestore = 9;
        public const uint VkF9 = 0x78;
        public const uint PwClientOnly = 0x1;
        public const uint PwRenderFullContent = 0x2;
        public const uint DibRgbColors = 0;
        public const int BiRgb = 0;

        public delegate bool EnumWindowsProc(nint hWnd, nint lParam);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowText(nint hWnd, StringBuilder text, int maxCount);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(nint hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(nint hWnd);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(nint hWnd, int command);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(nint hWnd);

        [DllImport("user32.dll")]
        public static extern bool GetClientRect(nint hWnd, out NativeRect rect);

        [DllImport("user32.dll")]
        public static extern nint GetDC(nint hWnd);

        [DllImport("user32.dll")]
        public static extern int ReleaseDC(nint hWnd, nint dc);

        [DllImport("user32.dll")]
        public static extern bool PrintWindow(nint hWnd, nint dc, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(nint hWnd, int id, uint modifiers, uint virtualKey);

        [DllImport("user32.dll")]
        public static extern bool UnregisterHotKey(nint hWnd, int id);

        [DllImport("gdi32.dll")]
        public static extern nint CreateCompatibleDC(nint dc);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteDC(nint dc);

        [DllImport("gdi32.dll")]
        public static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint bits, nint section, uint offset);

        [DllImport("gdi32.dll")]
        public static extern nint SelectObject(nint dc, nint obj);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(nint obj);

        [StructLayout(LayoutKind.Sequential)]
        public struct NativeRect
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BitmapInfoHeader
        {
            public int Size;
            public int Width;
            public int Height;
            public short Planes;
            public short BitCount;
            public int Compression;
            public int SizeImage;
            public int XPelsPerMeter;
            public int YPelsPerMeter;
            public int ClrUsed;
            public int ClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BitmapInfo
        {
            public BitmapInfoHeader Header;
            public uint FirstColor; // CreateDIBSection 32bpp 不读色表，占位即可
        }
    }
}
