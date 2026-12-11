using XingYuan.Core.Vision;

namespace XingYuan.Core.Tasks;

public enum DailyKind
{
    Clicked,
    Waited,
    Advanced,
    Failed,
    Finished,
}

/// <summary>
/// 一次 Tick 的结论。<see cref="Point"/> 是帧内像素坐标（只有 Clicked 才有），
/// 调用方按它去点，不需要再自己判断该点哪里。
/// </summary>
public sealed record DailyTick(DailyKind Kind, string Reason, string? Section = null, string? Target = null, Vec2? Point = null)
{
    public static DailyTick Click(string section, string target, Vec2 point, string reason) =>
        new(DailyKind.Clicked, reason, section, target, point);

    public static DailyTick Wait(string reason, string? section = null) => new(DailyKind.Waited, reason, section);

    public static DailyTick Advance(string section, string reason) => new(DailyKind.Advanced, reason, section);

    public static DailyTick Fail(string section, string reason) => new(DailyKind.Failed, reason, section);

    public static DailyTick Finish(string reason) => new(DailyKind.Finished, reason);
}
