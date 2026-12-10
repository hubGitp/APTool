using XingYuan.Core.Diagnostics;

namespace XingYuan.Core.Frames;

/// <summary>
/// 静止画面的“确认心跳”判据。
/// WGC 只在画面内容变化时出帧（见 README 不变式 16）：画面一停，帧龄就一直涨，任务读帧/点帧的
/// 新鲜度判据会把“看得见”误判成“看不见”。采集线程在确有把握时（会话健康、画面没变）周期打一次
/// 确认点，只推进 <see cref="FramePool.ConfirmLatest"/> 的确认时刻，不发布新帧、不改内容时间戳。
/// 判据与状态分开放：状态在帧池（所有采集源共用一份语义），这里只留纯函数，便于断言。
/// </summary>
public static class FrameConfirm
{
    /// <summary>
    /// 确认心跳间隔。要明显小于任务侧的 400ms 新鲜度门槛，否则“确认”本身就会断续；
    /// 也不能太小，免得把轮询频率当成画面在动。
    /// </summary>
    public const double IntervalMs = 200;

    /// <summary>
    /// 任务侧“这一帧还能不能用”的门槛（TaskRunner.TryFrame 的默认 400ms）。
    /// 确认心跳必须明显快于它，否则静止画面会在“能读 / 不能读”之间跳。
    /// </summary>
    public const double UsableMs = 400;

    /// <summary>
    /// 该不该打确认点。任何一条不满足都必须返回 false：宁可让任务等（旧行为），
    /// 也不能把“采集卡死 / 窗口被挪走 / 已暂停”伪装成“画面静止”。
    /// </summary>
    /// <param name="lastFrameTicks">最近一次真正出帧的时刻；0 表示还没有任何一帧。</param>
    /// <param name="nowTicks">当前时刻（<see cref="Clock.NowTicks"/>）。</param>
    /// <param name="paused">采集是否处于暂停。</param>
    /// <param name="sourceHealthy">采集通道健康（会话在、没被标记孤儿、上一帧处理没失败）。</param>
    /// <param name="geometryChanged">客户区的屏幕位置或尺寸与出帧时不一致。</param>
    /// <param name="intervalMs">最小间隔。</param>
    public static bool ShouldConfirm(
        long lastFrameTicks,
        long nowTicks,
        bool paused,
        bool sourceHealthy,
        bool geometryChanged,
        double intervalMs = IntervalMs)
    {
        if (lastFrameTicks == 0) return false;
        if (paused || !sourceHealthy || geometryChanged) return false;
        return Clock.TicksToMs(nowTicks - lastFrameTicks) >= intervalMs;
    }

    /// <summary>
    /// 没有新帧时的轮询间隔上限。按帧间隔睡会在低帧率档把心跳节流成锯齿：1fps 时 1000ms 才有一次
    /// 打点机会，确认龄在 0 与 1000ms 之间来回跳，越过 <see cref="UsableMs"/> 后任务就“时灵时不灵”。
    /// 取“帧间隔”与“心跳间隔”的较小值，只作用于没有新帧的那条分支（有帧时仍是正常节拍）。
    /// </summary>
    public static double IdleIntervalMs(double frameIntervalMs)
    {
        if (double.IsNaN(frameIntervalMs) || frameIntervalMs <= 0) return IntervalMs;
        return Math.Min(frameIntervalMs, IntervalMs);
    }

    /// <summary>
    /// 关闸之后有没有“新证据”证明采集还活着：真帧或确认点都算。
    /// 确认点只在采集健康时打（见 <see cref="ShouldConfirm"/> 的前置条件），采集卡死或暂停时两者都不会
    /// 刷新，闸门照旧不开——这是“静止页被打断后不必等画面再动一次”的安全前提。
    /// </summary>
    public static bool ProducedSinceClose(double frameAgeMs, double confirmAgeMs, double closedForMs)
        => frameAgeMs < closedForMs || confirmAgeMs < closedForMs;
}
