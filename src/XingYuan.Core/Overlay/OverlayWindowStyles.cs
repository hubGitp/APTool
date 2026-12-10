namespace XingYuan.Core.Overlay;

/// <summary>
/// 指引覆盖层的 Win32 标志位组合逻辑。**纯整数运算，不碰窗口句柄**，因为：
/// 覆盖层一旦被建出来就没法在冒烟断言里检查（要有桌面会话、要真窗口），
/// 而“鼠标穿透 + 采集隐身”恰恰是最容易配错、配错了又最难发现的一段（错了游戏点不到、或者被录进录像）。
/// 于是把组合关系抽成纯函数放 Core 里，App 侧只负责把结果写进窗口。
/// 常量值取自 WinUser.h / wingdi.h，写死在这里就不必 P/Invoke 一个只为了读常量的 DLL。
/// </summary>
public static class OverlayWindowStyles
{
    /// <summary>窗口不接收鼠标（点击穿透到下面的游戏窗口）。</summary>
    public const int WsExTransparent = 0x00000020;

    /// <summary>分层窗口。透明背景与采集隐身都建立在“窗口是分层的”这一前提上。</summary>
    public const int WsExLayered = 0x00080000;

    /// <summary>点击不抢焦点，覆盖层永远不该成为前台窗口。</summary>
    public const int WsExNoActivate = 0x08000000;

    /// <summary>工具窗口：不出现在任务栏，也不进 Alt+Tab。</summary>
    public const int WsExToolWindow = 0x00000080;

    /// <summary>无边框弹出窗口（GWL_STYLE 侧，不建标题栏与厚边框）。</summary>
    public const int WsPopup = unchecked((int)0x80000000);

    /// <summary><c>SetWindowDisplayAffinity</c> 的“正常参与采集”。</summary>
    public const uint WdaNone = 0x00000000;

    /// <summary><c>WDA_EXCLUDEFROMCAPTURE</c>：截图 / 录屏 / 采集 API 里看不到这个窗口（Win10 2004+）。</summary>
    public const uint WdaExcludeFromCapture = 0x00000011;

    /// <summary>
    /// 覆盖层要加的扩展样式。无论开关怎么配，分层 + 工具窗口这两条都必须有：
    /// 少了 <see cref="WsExLayered"/> 采集隐身不生效，少了 <see cref="WsExToolWindow"/> 任务栏里会多一个空窗口。
    /// </summary>
    public static int For(bool clickThrough, bool noActivate)
    {
        var style = WsExLayered | WsExToolWindow;
        if (clickThrough) style |= WsExTransparent;
        if (noActivate) style |= WsExNoActivate;
        return style;
    }

    /// <summary>
    /// 把想要的标志合并进窗口现有样式。<b>不能用赋值</b>：WPF 自己已经把 <see cref="WsExLayered"/> 等位设上了，
    /// 直接覆盖会连带清掉 WPF 的位，表现是“窗口变白底”或“一显示就黑屏”。
    /// </summary>
    public static int Merge(int current, int desired) => current | desired;

    /// <summary>覆盖层按“采集隐身”需要写的 affinity 值。</summary>
    public static uint AffinityFor(bool hideFromCapture) => hideFromCapture ? WdaExcludeFromCapture : WdaNone;

    /// <summary>采集隐身这一步的结果，用来决定要不要降级留痕。</summary>
    /// <param name="Excluded">窗口是否真的被排除在采集之外。</param>
    /// <param name="Degraded">是否降级（功能还在，但少了采集隐身）。</param>
    /// <param name="Reason">写日志用的原因码，失败时带 Win32 错误码。</param>
    public readonly record struct CaptureAffinityPlan(bool Excluded, bool Degraded, string Reason);

    /// <summary>
    /// <c>SetWindowDisplayAffinity</c> 失败时的降级判定：覆盖层照常显示（不能因为采集隐身失败就让主程序崩），
    /// 但必须留下可查的原因。三类失败分开报，排查时才知道是“没窗口”“API 失败”还是“系统不支持”。
    /// </summary>
    public static CaptureAffinityPlan ResolveCaptureAffinity(bool hwndValid, bool callSucceeded, int errorCode)
    {
        if (!hwndValid) return new CaptureAffinityPlan(false, true, "capture-affinity-no-hwnd");
        if (callSucceeded) return new CaptureAffinityPlan(true, false, "capture-excluded");
        return new CaptureAffinityPlan(false, true, $"capture-affinity-failed:0x{errorCode:X}");
    }
}
