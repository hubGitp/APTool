using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using XingYuan.Worker.Native;

namespace XingYuan.Worker;

/// <summary>
/// 诊断包里的"显示器与 DPI"段：虚拟桌面矩形 + 每台显示器的框、工作区、缩放。
/// 点偏了的另一半原因是缩放不一致（按 1920 抓帧、按 1536 点击），
/// 光看 <c>metrics/frames.csv</c> 的 w/h 分不出"窗口变了"还是"缩放变了"。
/// </summary>
internal static class DiagnosticsDisplay
{
    public static JsonObject Build()
    {
        var node = new JsonObject
        {
            // 采集进程启动时就把自己设成按显示器感知 v2；这里只是把"设了"写进包里做旁证。
            ["dpiAwareness"] = "按显示器感知 v2",
            ["virtualScreen"] = new JsonObject
            {
                ["x"] = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN),
                ["y"] = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN),
                ["width"] = Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN),
                ["height"] = Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN),
            },
        };

        var monitors = new JsonArray();
        var index = 0;
        var primary = -1;
        var size = Marshal.SizeOf<Win32.MONITORINFO>();

        // 回调是原生栈进来的：任何一处失败都只跳过这台，不让异常穿回去把整包弄挂。
        Win32.EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            var info = new Win32.MONITORINFO { cbSize = size };
            if (!Win32.GetMonitorInfoW(monitor, ref info)) return true;

            var dpiX = 96u;
            var dpiY = 96u;
            var known = Win32.GetDpiForMonitor(monitor, Win32.MDT_EFFECTIVE_DPI, out dpiX, out dpiY) == 0 && dpiX > 0;
            var effective = known ? dpiX : 96u;
            var isPrimary = (info.dwFlags & Win32.MONITORINFOF_PRIMARY) != 0;
            if (isPrimary) primary = index;

            monitors.Add(new JsonObject
            {
                ["index"] = index,
                ["primary"] = isPrimary,
                ["frame"] = RectNode(info.rcMonitor),
                ["work"] = RectNode(info.rcWork),
                ["dpi"] = (int)effective,
                // 缩放写百分比：96 → 100、144 → 150。排查时一眼就能对上系统设置里那个数字。
                ["scalePercent"] = (int)Math.Round(effective * 100.0 / 96.0, MidpointRounding.AwayFromZero),
                ["dpiKnown"] = known,
            });
            index++;
            return true;
        }, 0);

        node["monitorCount"] = monitors.Count;
        node["primaryMonitor"] = primary;
        node["monitors"] = monitors;
        node["summary"] = monitors.Count == 0
            ? "没有枚举到显示器"
            : $"共 {monitors.Count} 台显示器，主屏第 {primary} 台";
        return node;
    }

    private static JsonObject RectNode(Win32.RECT rect) => new()
    {
        ["x"] = rect.Left,
        ["y"] = rect.Top,
        ["width"] = rect.Width,
        ["height"] = rect.Height,
    };
}
