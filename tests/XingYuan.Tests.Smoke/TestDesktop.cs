using System.Runtime.InteropServices;
using XingYuan.Core;
using XingYuan.Core.Capture;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;

// 1-2 新增测试用的两支“桌面替身”：一个读真实虚拟桌面尺寸，一个能精确控制帧号的假采集源。
// 独立成文件是为了让 ObserveScenarios.cs 只留场景断言（各自 ≤300 行）。

/// <summary>
/// 桌面几何与窗口操作的 P/Invoke。input.drift 的探测网格必须按真实虚拟桌面生成：
/// 写死 1920×1080 时，非 1080p 桌面上有点会落到屏幕外，同一构建的 maxErr 能从 1px 跳到 353px。
/// </summary>
internal static class Screens
{
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
    private const int SW_MINIMIZE = 6;
    private const int SW_RESTORE = 9;
    private const uint SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);

    /// <summary>
    /// 主屏宽高（物理像素）。<b>刻意不用虚拟桌面尺寸</b>：本机实测虚拟桌面是 4480×1440 的两屏拼接，
    /// 而它的可用像素是两块屏的并集而不是矩形——跨屏的网格点会落到“哪个屏都不属于”的坐标上，
    /// 光标被系统夹到别处，maxErr 直接飙到 6830px。探测网格只铺主屏，才是确定性的。
    /// </summary>
    public static int Width => Math.Max(1, GetSystemMetrics(SM_CXSCREEN));

    public static int Height => Math.Max(1, GetSystemMetrics(SM_CYSCREEN));

    public static void Minimize(nint hwnd) => ShowWindow(hwnd, SW_MINIMIZE);

    /// <summary>前台窗口是不是它。还原后用它确认“抢回前台”真的成功，而不是静默失败后让断言红得莫名其妙。</summary>
    public static bool IsForeground(nint hwnd) => GetForegroundWindow() == hwnd;

    /// <summary>还原窗口并抢回前台：输入守门与中断恢复都要求“目标窗口在前台”。</summary>
    public static void RestoreForeground(nint hwnd)
    {
        ShowWindow(hwnd, SW_RESTORE);
        SetWindowPos(hwnd, -1 /* HWND_TOPMOST */, 0, 0, 0, 0, 0x0001 | 0x0002 | SWP_NOACTIVATE);
        SetForegroundWindow(hwnd);
    }
}

/// <summary>
/// 只发帧的假采集源：观察会话的断言要能精确控制“帧号有没有变”。
/// 复用现成的 <c>FakeFrameSource</c> 不行——它每次都用帧号 0 发帧，观察会话会永远跳过。
/// </summary>
internal sealed class PoolFrameSource : IFrameSource
{
    private readonly FramePool _pool = new(3);

    public CaptureMode Mode => CaptureMode.BitBlt;
    public RectI ClientRect { get; private set; } = new(0, 0, 1920, 1080);

    /// <summary>确认龄：假源没有心跳，等于最新帧的内容帧龄（与旧判据一致）。</summary>
    public double FrameConfirmAgeMs => _pool.ConfirmAgeMs;
    public bool IsRunning { get; private set; } = true;
    public CaptureOptions Options { get; private set; } = new();

    public bool TryStart(nint windowHandle, CaptureOptions options, out CaptureFailure failure)
    {
        Options = options;
        IsRunning = true;
        failure = CaptureFailure.None;
        return true;
    }

    public bool ApplyOptions(CaptureOptions options)
    {
        Options = options;
        return true;
    }

    public void SetPaused(bool paused) { }

    public void Stop() => IsRunning = false;

    /// <summary>
    /// 发一帧灰图。帧号由 <see cref="FramePool.Publish"/> 自己按发布次数递增（调用方传的值会被覆盖），
    /// 所以“帧号有没有变”完全由“有没有再发布一帧”决定：不发布就是同一幅画面。
    /// </summary>
    public bool Publish(int width = 1920, int height = 1080, byte brightness = 130)
    {
        var buffer = _pool.Rent(width * height * 3);
        if (buffer is null) return false;
        Array.Fill(buffer.Pixels, brightness, 0, width * height * 3);
        ClientRect = new RectI(0, 0, width, height);
        _pool.Publish(buffer, new FrameMeta(0, Clock.NowTicks(), ClientRect, width, height, width * 3, PixelFormat.Bgr24));
        return true;
    }

    public bool TryGetLatest(out FrameLease frame) => _pool.TryGetLatest(out frame);

    public CaptureStats Snapshot() => CaptureStats.Empty with { Mode = CaptureMode.BitBlt };

    public void Dispose() => _pool.Dispose();
}
