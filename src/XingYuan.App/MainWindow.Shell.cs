using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace XingYuan.App;

/// <summary>
/// 窗口外壳：自定义标题栏、窗口位置记忆、无边框最大化约束、键盘快捷键。
/// 只管窗口自己，不碰业务——业务在 Session（服务）与 Pages（页面）里。
/// </summary>
public partial class MainWindow
{
    private static string UiStatePath => Path.Combine(AppData, "ui-state.json");

    /// <summary>窗口位置/尺寸的持久化形状。只是"上次关在哪"，与业务无关。</summary>
    private sealed record UiState(double Left, double Top, double Width, double Height, bool Maximized);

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

    // ===== 键盘快捷键：与同类工具的习惯对齐（Ctrl+L 清空日志、Ctrl+E 导出诊断包） =====

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;

        if (e.Key == Key.L)
        {
            ClearLogRequested?.Invoke();
            e.Handled = true;
        }
        else if (e.Key == Key.E)
        {
            _ = ExportDiagnosticsAsync();
            e.Handled = true;
        }
        else if (e.Key == Key.G)
        {
            // 2-5：指引覆盖层开关（独立顶层窗口，鼠标穿透且不进截图）
            ToggleGuidanceOverlay();
            e.Handled = true;
        }
    }

    // ===== 自定义标题栏（WindowStyle=None + WindowChrome）：可拖、可双击最大化、可缩放 =====

    private void OnTitleDragMouseDown(object sender, MouseButtonEventArgs e)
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

    private void OnMinButtonClicked(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaxButtonClicked(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void OnCloseButtonClicked(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        // WM_GETMINMAXINFO 已把最大化约束到工作区，这里不再需要内缩补偿（内缩会露出底色缺口）。
        RootGrid.Margin = new Thickness(0);
        var maximized = WindowState == WindowState.Maximized;
        MaxIconPath.Data = (Geometry)FindResource(maximized ? "IconRestore" : "IconMax");
        MaxButton.ToolTip = maximized ? "还原" : "最大化";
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
}
