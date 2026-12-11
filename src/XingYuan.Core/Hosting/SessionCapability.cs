namespace XingYuan.Core.Hosting;

/// <summary>目标窗口的三种能力状态（3-6：前台执行 / 后台观察 / 采集不可用）。</summary>
public enum CapabilityKind
{
    /// <summary>窗口在前台且有帧：允许发输入。</summary>
    Foreground,

    /// <summary>窗口被切走或最小化：只观察、不发输入，且不许偷偷用 PostMessage 绕回去。</summary>
    BackgroundObserve,

    /// <summary>没有窗口或没有采集：什么都不能做。</summary>
    CaptureUnavailable,
}

/// <summary>一次能力判定的结果。界面与心跳都读它，避免两处各判一套。</summary>
public readonly record struct CapabilityState(CapabilityKind Kind, string Reason)
{
    /// <summary>能不能向游戏发输入——与 <see cref="AccountSessionSnapshot.CanSendInput"/> 是「与」的关系：两个都必须为真。</summary>
    public bool CanSendInput => Kind == CapabilityKind.Foreground;

    /// <summary>走协议的字符串值：<c>foreground</c> / <c>background</c> / <c>unavailable</c>。</summary>
    public string Wire => Kind switch
    {
        CapabilityKind.Foreground => "foreground",
        CapabilityKind.BackgroundObserve => "background",
        _ => "unavailable",
    };

    public override string ToString() => $"{Wire}({Reason})";
}

/// <summary>
/// 能力判据（纯函数）。
/// <para>
/// 为什么把判定从 Worker 里抽出来：这条规则决定「能不能发键鼠」，一旦散成两三处 if，
/// 就会出现「前台判据放行、任务侧又拦一次」的不一致。这里只有一个入口，Worker 只负责采样三个布尔值。
/// </para>
/// </summary>
public static class SessionCapability
{
    /// <summary>采样：有没有窗口、窗口是否前台、是否最小化、采集是否在跑。</summary>
    public static CapabilityState Evaluate(bool hasWindow, bool isForeground, bool isMinimized, bool captureRunning)
    {
        if (!captureRunning) return new CapabilityState(CapabilityKind.CaptureUnavailable, "capture-stopped");
        if (!hasWindow) return new CapabilityState(CapabilityKind.CaptureUnavailable, "window-not-found");
        if (isMinimized) return new CapabilityState(CapabilityKind.BackgroundObserve, "window-minimized");
        if (!isForeground) return new CapabilityState(CapabilityKind.BackgroundObserve, "window-background");
        return new CapabilityState(CapabilityKind.Foreground, "window-foreground");
    }

    /// <summary>
    /// 启动任务（StartTask）的准入判据。
    /// <para>
    /// 与 <see cref="CapabilityState.CanSendInput"/> 有意不同：<c>capture-stopped</c> 时必须放行——
    /// 停过任务之后采集本来就已经停了，再按「现在能不能发键」判就会把「Stop → 再 StartTask」
    /// 这条路永久堵死（只能重启 Worker）。真正要拦的是后台观察和窗口消失。
    /// </para>
    /// </summary>
    public static bool AllowsStartTask(CapabilityState state) => state.Kind switch
    {
        CapabilityKind.BackgroundObserve => false,
        CapabilityKind.CaptureUnavailable => !string.Equals(state.Reason, "window-not-found", StringComparison.Ordinal),
        _ => true,
    };
}
