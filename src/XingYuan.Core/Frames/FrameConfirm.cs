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
}
