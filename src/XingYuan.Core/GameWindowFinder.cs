using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using XingYuan.Core.Windowing;

namespace MapApp;

/// <summary>通过 Win32 枚举窗口，查找游戏进程名。用于定位器精确定位游戏窗口。</summary>
public static class GameWindowFinder
{
    // 进程名前缀候选（与 Python 端 wincap.PROC_PREFIXES 保持一致）
    private static readonly string[] ProcPrefixes =
    {
        "azurpromilia", "promilia", "manjuu", "azurlane", "lvyu",
    };

    // 窗口标题关键词候选
    private static readonly string[] TitleKeys =
    {
        "蓝色星原", "旅谣", "azur promilia", "promilia", "辰蓝双星",
    };

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int count);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref POINT point);

    private static string GetProcessName(uint pid)
    {
        try
        {
            using var p = Process.GetProcessById((int)pid);   // 枚举里每个窗口都会调，句柄必须立即还
            return p.ProcessName.ToLowerInvariant();
        }
        catch
        {
            return "";
        }
    }

    private static string GetWindowTitle(IntPtr hWnd)
    {
        var sb = new StringBuilder(512);
        GetWindowTextW(hWnd, sb, 512);
        return sb.ToString().ToLowerInvariant();
    }

    /// <summary>
    /// 查找游戏窗口，返回其进程名（如 "azurpromilia"），找不到返回 null。
    /// 优先精确匹配进程名前缀，其次按窗口标题关键词兜底。
    /// </summary>
    public static string? FindGameProcessName() => FindCore(false)?.ProcessName;

    /// <summary>
    /// 更严格的判定：窗口还必须像「游戏主画面」（未最小化、不小于 640×360）。
    /// UI 上用它来决定是否提示「未找到游戏窗口」——启动器、更新器、残留的小窗口
    /// 不该被算成找到了游戏，否则游戏没开也会显示「等待游戏画面」。
    /// 严格模式只认白名单进程，标题兜底不参与判定（避免浏览器/启动器误报）。
    /// </summary>
    public static string? FindGameProcessNameStrict() => FindCore(true)?.ProcessName;

    /// <summary>查找游戏窗口，返回统一窗口身份；宽松模式（含标题兜底），找不到返回 null。</summary>
    public static GameWindowInfo? FindGameWindow() => FindCore(false);

    /// <summary>严格模式：只认白名单进程，返回统一窗口身份，找不到返回 null。</summary>
    public static GameWindowInfo? FindGameWindowStrict() => FindCore(true);

    private static GameWindowInfo? FindCore(bool strict)
    {
        Match? procMatch = null;    // 白名单进程名前缀命中
        Match? titleMatch = null;   // 标题关键词兜底
        int selfPid = Environment.ProcessId;   // 本程序窗口标题也含「蓝色星原」，必须排除，否则会把自己当成游戏

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            if (strict && IsIconic(hWnd)) return true;
            if (strict && GetWindowRect(hWnd, out var r)
                && (r.Right - r.Left < 640 || r.Bottom - r.Top < 360)) return true;

            GetWindowThreadProcessId(hWnd, out uint pid);
            if ((int)pid == selfPid) return true;   // 自己
            var name = GetProcessName(pid);

            if (!string.IsNullOrEmpty(name))
            {
                foreach (var p in ProcPrefixes)
                {
                    if (name.StartsWith(p))
                    {
                        procMatch = new Match(hWnd, pid, name, GetWindowTitle(hWnd));
                        return false; // 找到精确匹配，停止枚举
                    }
                }
            }
            if (string.IsNullOrEmpty(name)) return true;   // 名字取不到就别拿去兜底

            var title = GetWindowTitle(hWnd);
            foreach (var k in TitleKeys)
            {
                if (title.Contains(k))
                {
                    titleMatch ??= new Match(hWnd, pid, name, title); // 记录兜底候选
                    break;
                }
            }
            return true;
        }, IntPtr.Zero);

        // 严格模式只认白名单进程，标题兜底不参与「已识别」判定。
        var selected = strict ? procMatch : (procMatch ?? titleMatch);
        return selected is { } m ? BuildInfo(m) : null;
    }

    private static GameWindowInfo BuildInfo(Match m)
    {
        GetClientRect(m.Hwnd, out var client);
        uint dpi = GetDpiForWindow(m.Hwnd);
        var origin = new POINT();
        ClientToScreen(m.Hwnd, ref origin);
        return new GameWindowInfo(
            m.Hwnd, m.Pid, m.Name, m.Title,
            client.Right, client.Bottom,
            (int)dpi,
            origin.X, origin.Y);
    }

    private readonly record struct Match(nint Hwnd, uint Pid, string Name, string Title);
}
