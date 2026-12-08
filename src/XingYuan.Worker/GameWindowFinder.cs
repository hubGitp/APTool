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

    public static bool Activate(nint hWnd) => Win32.SetForegroundWindow(hWnd);
}
