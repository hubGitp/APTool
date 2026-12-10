using System.Runtime.InteropServices;
using System.Text;

namespace XingYuan.Worker.Native;

internal static class Win32
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)]
        public uint[] bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    internal struct INPUT
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public MOUSEINPUT mi;
        [FieldOffset(8)] public KEYBDINPUT ki;
    }

    internal const int INPUT_MOUSE = 0;
    internal const int INPUT_KEYBOARD = 1;
    internal const uint KEYEVENTF_KEYDOWN = 0x0000;
    internal const uint KEYEVENTF_KEYUP = 0x0002;
    internal const uint KEYEVENTF_SCANCODE = 0x0008;
    internal const uint MOUSEEVENTF_MOVE = 0x0001;
    internal const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    internal const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    internal const uint MOUSEEVENTF_LEFTUP = 0x0004;
    internal const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    internal const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    internal const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    internal const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    internal const uint MOUSEEVENTF_WHEEL = 0x0800;
    internal const uint BI_RGB = 0;
    internal const uint DIB_RGB_COLORS = 0;
    internal const uint SRCCOPY = 0x00CC0020;
    internal const int SM_XVIRTUALSCREEN = 76;
    internal const int SM_YVIRTUALSCREEN = 77;
    internal const int SM_CXVIRTUALSCREEN = 78;
    internal const int SM_CYVIRTUALSCREEN = 79;
    internal const uint GW_OWNER = 4;

    [DllImport("user32.dll")] internal static extern nint GetDC(nint hWnd);
    [DllImport("user32.dll")] internal static extern int ReleaseDC(nint hWnd, nint hDC);
    [DllImport("user32.dll")] internal static extern bool GetClientRect(nint hWnd, out RECT rect);
    [DllImport("user32.dll")] internal static extern bool GetWindowRect(nint hWnd, out RECT rect);
    [DllImport("user32.dll")] internal static extern bool ClientToScreen(nint hWnd, ref POINT point);

    /// <summary>
    /// Per-monitor DPI aware v2。不设这一条，WGC 的 `item.Size` 与 SendInput 用的坐标会被系统
    /// 按缩放虚拟化，DPI≠100% 时帧是 1920 宽、点击却按 1536 算。
    /// </summary>
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool SetProcessDpiAwarenessContext(nint context);

    internal static readonly nint DpiAwarenessContextPerMonitorAwareV2 = -4;

    /// <summary>DWM 的“可见窗口边界”（不含不可见的拖拽阴影），WGC 的抓取尺寸与它一致。</summary>
    [DllImport("dwmapi.dll")]
    internal static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out RECT value, int size);

    internal const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

    /// <summary>
    /// 把系统定时器精度提到 1ms。默认 15.6ms 的粒度会让 `Thread.Sleep(33-耗时)` 实际睡到 ~31ms，
    /// 30fps 目标只能跑到 21fps（本轮实测：WGC 与 BitBlt 都被压到 21fps，原因就是它）。
    /// 代价是整机深度睡眠变浅，所以只在 Worker 运行期间提高，退出时立刻恢复。
    /// </summary>
    [DllImport("winmm.dll")] internal static extern uint timeBeginPeriod(uint milliseconds);
    [DllImport("winmm.dll")] internal static extern uint timeEndPeriod(uint milliseconds);
    [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] internal static extern bool IsWindow(nint hWnd);
    [DllImport("user32.dll")] internal static extern bool IsIconic(nint hWnd);
    [DllImport("user32.dll")] internal static extern int GetWindowTextLength(nint hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern int GetWindowText(nint hWnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern int GetClassName(nint hWnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(nint hWnd, out uint pid);
    [DllImport("user32.dll")] internal static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);
    [DllImport("user32.dll")] internal static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] internal static extern bool RegisterHotKey(nint hWnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] internal static extern bool UnregisterHotKey(nint hWnd, int id);
    [DllImport("user32.dll")] internal static extern int GetMessageW(out MSG msg, nint hWnd, uint min, uint max);
    [DllImport("user32.dll")] internal static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] internal static extern nint DispatchMessageW(ref MSG msg);
    [DllImport("user32.dll")] internal static extern void PostThreadMessageW(uint threadId, uint msg, nint wParam, nint lParam);
    [DllImport("kernel32.dll")] internal static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] internal static extern uint MapVirtualKeyW(uint code, uint mapType);

    internal delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    internal struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public POINT pt;
    }

    [DllImport("gdi32.dll")] internal static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] internal static extern nint CreateCompatibleBitmap(nint hdc, int width, int height);
    [DllImport("gdi32.dll")] internal static extern bool DeleteObject(nint handle);
    [DllImport("gdi32.dll")] internal static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")]
    internal static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] internal static extern nint SelectObject(nint hdc, nint handle);
    [DllImport("gdi32.dll")] internal static extern bool BitBlt(nint dest, int x, int y, int width, int height, nint src, int srcX, int srcY, uint rop);
    [DllImport("gdi32.dll")] internal static extern int GetDIBits(nint hdc, nint hBitmap, uint start, uint lines, byte[] bits, ref BITMAPINFO info, uint usage);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern uint SendInput(uint count, INPUT[] inputs, int size);

    internal static void SendKey(ushort virtualKey, bool up)
    {
        var scan = (ushort)MapVirtualKeyW(virtualKey, 0);
        var input = new INPUT
        {
            type = INPUT_KEYBOARD,
            ki = new KEYBDINPUT
            {
                wVk = 0,
                wScan = scan,
                dwFlags = KEYEVENTF_SCANCODE
                          | (up ? KEYEVENTF_KEYUP : KEYEVENTF_KEYDOWN)
                          | (IsExtendedKey(virtualKey) ? KEYEVENTF_EXTENDEDKEY : 0),
                time = 0,
                dwExtraInfo = 0,
            },
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    /// <summary>
    /// 这些键的扫描码要靠 `KEYEVENTF_EXTENDEDKEY` 才区分得出来（0xE0 前缀）：
    /// 不带的话方向键/Insert/Delete 在多数游戏里等于没按，而且会和数字小键盘撞码。
    /// </summary>
    internal static bool IsExtendedKey(int virtualKey) => virtualKey switch
    {
        0x21 or 0x22 or 0x23 or 0x24 => true, // PageUp / PageDown / End / Home
        0x25 or 0x26 or 0x27 or 0x28 => true, // Left / Up / Right / Down
        0x2D or 0x2E => true,                 // Insert / Delete
        0x5B or 0x5C or 0x5D => true,         // LWin / RWin / Apps
        0xA3 or 0xA5 => true,                 // 右 Ctrl / 右 Alt
        0x6F => true,                         // 小键盘除号
        0x90 => true,                         // NumLock
        _ => false,
    };

    internal static void SendMouse(uint flags)
    {
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            mi = new MOUSEINPUT { dx = 0, dy = 0, mouseData = 0, dwFlags = flags, time = 0, dwExtraInfo = 0 },
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    /// <summary>给“零漂移”探测用：发完移动要读回系统里的真实光标位置。</summary>
    [DllImport("user32.dll")]
    internal static extern bool GetCursorPos(out POINT point);

    // ===== 显示器枚举与每屏 DPI（诊断包要它：多屏错位与缩放不一致是"点偏了"的另一大来源） =====

    [StructLayout(LayoutKind.Sequential)]
    internal struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    internal delegate bool MonitorEnumProc(nint hMonitor, nint hdc, nint lprc, nint data);

    [DllImport("user32.dll")]
    internal static extern bool EnumDisplayMonitors(nint hdc, nint clip, MonitorEnumProc proc, nint data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFO info);

    /// <summary>每屏 DPI。进程按显示器感知 v2 时返回真实值；1 表示 effective dpi。</summary>
    [DllImport("shcore.dll")]
    internal static extern int GetDpiForMonitor(nint hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    internal const int MDT_EFFECTIVE_DPI = 0;
    internal const uint MONITORINFOF_PRIMARY = 1;

    /// <summary>F10 热键注册失败时的降级探测（低级钩子要管理员/易被杀软拦，这里用轮询）。</summary>
    [DllImport("user32.dll")]
    internal static extern short GetAsyncKeyState(int virtualKey);

    internal const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    internal const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
}
