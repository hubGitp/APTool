using System.Diagnostics;

namespace XingYuan.Core.Diagnostics;

/// <summary>
/// 统一时间源。帧龄、位置新鲜度、节拍都用它，禁止混用 TickCount64 / DateTime / Stopwatch。
/// Stopwatch 是单调时钟，不受系统时间调整与休眠唤醒的时间跳变影响（TickCount64 也不跳，但跨 API 换算容易错）。
/// </summary>
public static class Clock
{
    /// <summary>1 秒对应的 tick 数。</summary>
    public static readonly long TicksPerSecond = Stopwatch.Frequency;

    public static long NowTicks() => Stopwatch.GetTimestamp();

    public static double TicksToMs(long ticks) => ticks * 1000.0 / TicksPerSecond;

    public static long MsToTicks(double milliseconds) => (long)(milliseconds * TicksPerSecond / 1000.0);

    /// <summary>从一个 tick 到现在的毫秒数；参数为 0 时返回 +∞（表示“从未有过”）。</summary>
    public static double AgeMs(long sinceTicks) =>
        sinceTicks == 0 ? double.PositiveInfinity : TicksToMs(NowTicks() - sinceTicks);
}
