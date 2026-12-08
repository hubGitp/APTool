namespace XingYuan.Worker.Capture;

/// <summary>采集矩形（相对客户区左上角，单位物理像素）。</summary>
public readonly record struct Roi(int X, int Y, int Width, int Height);

/// <summary>采集源的行为选项：目标帧率上限、可选 ROI、最大在途帧数。</summary>
public sealed record CaptureOptions
{
    /// <summary>帧率上限（帧/秒）；null 表示不限。采集源据此节流。</summary>
    public double? MaxFps { get; init; }

    /// <summary>只采集客户区内的该子矩形；null 表示全幅。</summary>
    public Roi? Roi { get; init; }

    /// <summary>帧缓冲池最多保留的在途缓冲数，超过时丢旧帧。</summary>
    public int MaxInFlight { get; init; } = 4;
}
