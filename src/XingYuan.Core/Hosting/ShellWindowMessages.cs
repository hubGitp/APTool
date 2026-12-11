namespace XingYuan.Core.Hosting;

/// <summary>
/// WndProc 钩子对一条窗口消息的处理去向。裁决只在这里做，钩子与冒烟断言共用同一份实现：
/// 早期版本把「消息种类判断」写在钩子里、测试再照抄一份模型，钩子退化时断言照样全绿。
/// </summary>
public enum ShellWindowRoute
{
    /// <summary>旁路：不动 lParam，也不吃消息（handled 必须保持 false，否则 WPF 会吞掉绘制与输入）。</summary>
    None,

    /// <summary>WM_HOTKEY：App 侧只认 F9 启动游戏；F10 紧急停止归 Worker，两边不抢。</summary>
    Hotkey,

    /// <summary>WM_GETMINMAXINFO：<c>lParam</c> 指向 MINMAXINFO，无边框窗口靠它把最大化收敛到工作区。</summary>
    MaximizeInfo,
}

/// <summary>
/// 壳层窗口消息常量与派发裁决。
/// </summary>
/// <remarks>
/// 2026-12-11 的启动即崩溃就是「钩子不分消息种类、把任意 lParam 当 MINMAXINFO 指针」导致的：
/// 窗口创建后第一条非 WM_HOTKEY 消息（lParam 常为 0）就抛 NullReferenceException，进程在画出窗口前终止，
/// 表现为「双击没反应」。所以这里只剩一个入口 <see cref="Classify"/>：除 WM_GETMINMAXINFO 外一律 <see cref="ShellWindowRoute.None"/>。
/// </remarks>
public static class ShellWindowMessages
{
    /// <summary>WM_HOTKEY。</summary>
    public const int WmHotkey = 0x0312;

    /// <summary>WM_GETMINMAXINFO。</summary>
    public const int WmGetMinMaxInfo = 0x0024;

    /// <summary>裁决一条窗口消息的去向（钩子与冒烟断言共用）。</summary>
    public static ShellWindowRoute Classify(int msg)
    {
        if (msg == WmHotkey) return ShellWindowRoute.Hotkey;
        if (msg == WmGetMinMaxInfo) return ShellWindowRoute.MaximizeInfo;
        return ShellWindowRoute.None;
    }

    /// <summary>这条去向要不要把 <c>handled</c> 置真（吃掉消息）。旁路必须返回 false。</summary>
    public static bool MarksHandled(ShellWindowRoute route) => route != ShellWindowRoute.None;

    /// <summary>是不是 <c>lParam</c> 指向 MINMAXINFO 的那条消息。</summary>
    public static bool IsMaximizeInfo(int msg) => Classify(msg) == ShellWindowRoute.MaximizeInfo;

    /// <summary>是不是热键消息。</summary>
    public static bool IsHotkey(int msg) => Classify(msg) == ShellWindowRoute.Hotkey;
}
