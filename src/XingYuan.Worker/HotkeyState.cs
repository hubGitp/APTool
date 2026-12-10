namespace XingYuan.Worker;

/// <summary>
/// 紧急停止热键（F10）当前的注册结果，供状态快照读取。
///
/// 热键线程在独立线程里注册（<c>RegisterHotKey</c> 失败会降级为 <c>GetAsyncKeyState</c> 轮询），
/// 以前这个结果只写进服务日志；界面侧看不到，用户按了没反应只能猜。
/// 这里只放一个字符串出口，写完就不改（RegisterHotKey 只在启动时试一次）。
/// </summary>
internal static class HotkeyState
{
    /// <summary>注册成系统级热键（游戏在前台也收得到）。</summary>
    internal const string Registered = "registered";

    /// <summary>注册不上，已降级为轮询（功能仍在，但要多花一点 CPU）。</summary>
    internal const string Polled = "polled";

    private static volatile string _mode = string.Empty;

    /// <summary>结果码：<see cref="Registered"/> / <see cref="Polled"/>；还没试过时为空串。</summary>
    internal static string Mode => _mode;

    /// <summary>热键线程把注册结果报上来。</summary>
    internal static void Report(bool registered) => _mode = registered ? Registered : Polled;
}
