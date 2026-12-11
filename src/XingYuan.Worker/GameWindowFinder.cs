using System.Diagnostics;
using System.Text;
using XingYuan.Worker.Native;

namespace XingYuan.Worker;

/// <summary>
/// 找游戏窗口。优先进程名，其次标题关键词；找不到返回 0。
/// 只读窗口信息，不做任何进程注入。
/// </summary>
internal static class GameWindowFinder
{
    private static readonly string[] ProcessNames = { "AzurPromilia.exe", "AZUPRO_JP.exe" };
    private static readonly string[] TitleKeywords = { "蓝色星原", "Azur Promilia", "アズールプロミリア" };

    /// <summary>进程名是否属于游戏（App 弹层枚举与 Worker 校验共用同一份名单，避免两处漂移）。</summary>
    public static bool IsGameProcessName(string processName) =>
        ProcessNames.Any(n => string.Equals(n, processName, StringComparison.OrdinalIgnoreCase));

    /// <summary>游戏进程名（App 顶栏弹层枚举窗口时也用这份名单）。</summary>
    public static IReadOnlyList<string> GameProcessNames => ProcessNames;

    /// <summary>窗口所属进程名（带 .exe 后缀；进程已退出返回空串）。</summary>
    public static string ProcessNameOf(nint hWnd)
    {
        Win32.GetWindowThreadProcessId(hWnd, out var pid);
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName + ".exe";
        }
        catch
        {
            return string.Empty;
        }
    }

    public static (nint Handle, string Reason) Find(string? overrideProcess = null)
    {
        // 之前 Prepend 的返回值被丢掉了，override 实际无效；这里显式合并。
        var names = overrideProcess is null
            ? ProcessNames
            : new[] { overrideProcess }.Concat(ProcessNames).ToArray();

        nint best = 0;
        var bestScore = 0;

        Win32.EnumWindows((hWnd, _) =>
        {
            if (!IsCandidate(hWnd)) return true;

            uint pid;
            Win32.GetWindowThreadProcessId(hWnd, out pid);
            string processName = string.Empty;
            try
            {
                using var process = Process.GetProcessById((int)pid);
                processName = process.ProcessName + ".exe";
            }
            catch
            {
                return true;
            }

            var title = Title(hWnd);
            var score = 0;
            if (names.Any(n => string.Equals(n, processName, StringComparison.OrdinalIgnoreCase))) score += 10;
            if (TitleKeywords.Any(k => title.Contains(k, StringComparison.OrdinalIgnoreCase))) score += 5;

            if (score > bestScore)
            {
                bestScore = score;
                best = hWnd;
            }

            return true;
        }, nint.Zero);

        return best == 0
            ? (nint.Zero, "window-not-found")
            : (best, "ok");
    }

    private static bool IsCandidate(nint hWnd)
    {
        if (!Win32.IsWindow(hWnd) || Win32.IsIconic(hWnd)) return false;
        var rect = default(Win32.RECT);
        if (!Win32.GetClientRect(hWnd, out rect)) return false;
        return rect.Width > 640 && rect.Height > 360;
    }

    public static string Title(nint hWnd)
    {
        var length = Win32.GetWindowTextLength(hWnd);
        if (length <= 0) return string.Empty;
        var buffer = new StringBuilder(length + 1);
        Win32.GetWindowText(hWnd, buffer, buffer.Capacity);
        return buffer.ToString();
    }

    public static bool IsForeground(nint hWnd) => Win32.GetForegroundWindow() == hWnd;

    /// <summary>客户区的屏幕坐标与尺寸。输入前用它比对，几何变了就不能再按旧坐标点。</summary>
    public static bool TryGetClientRect(nint hWnd, out Core.RectI rect)
    {
        rect = Core.RectI.Empty;
        if (!Win32.IsWindow(hWnd)) return false;

        var native = default(Win32.RECT);
        if (!Win32.GetClientRect(hWnd, out native) || native.Width <= 0 || native.Height <= 0) return false;

        var origin = new Win32.POINT { X = 0, Y = 0 };
        if (!Win32.ClientToScreen(hWnd, ref origin)) return false;

        rect = new Core.RectI(origin.X, origin.Y, native.Width, native.Height);
        return true;
    }

    public static bool Activate(nint hWnd) => Win32.SetForegroundWindow(hWnd);
}
