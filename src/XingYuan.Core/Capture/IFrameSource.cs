using XingYuan.Core.Frames;

namespace XingYuan.Core.Capture;

public enum CaptureMode
{
    /// <summary>Windows.Graphics.Capture：窗口化 / 无边框 / 被遮挡也能抓，首选。</summary>
    Wgc = 0,
    /// <summary>GDI BitBlt：独占全屏、WGC 不支持、老系统兜底。</summary>
    BitBlt = 1,
    /// <summary>先试 WGC，平台/窗口不满足时自动回 BitBlt 并把原因写进状态（默认）。</summary>
    Auto = 2,
    /// <summary>回放：从录制里发帧，不碰屏幕（0-6 回放骨架）。不能被 `SetConfig` 选中。</summary>
    Replay = 3,
    /// <summary>GDI BitBlt 变体：仅前台时出帧，窗口被遮挡/失焦时不发布帧。</summary>
    ForegroundBitBlt = 4,
    /// <summary>PrintWindow(PW_RENDERFULLCONTENT)：慢、兼容性最好——被遮挡也能抓到窗口自身内容。</summary>
    BitBltRenderFull = 5,
}

public enum CaptureFailure
{
    None = 0,
    WindowNotFound,
    WindowMinimized,
    WgcUnsupported,
    BlackFrame,
    GeometryChanged,
    Timeout,
    /// <summary>ForegroundBitBlt：窗口不在前台，本轮不发布帧（等待回到前台）。</summary>
    NotForeground,
}

public sealed record CaptureOptions
{
    public CaptureMode Mode { get; init; } = CaptureMode.Auto;
    /// <summary>采集目标帧率。30fps 是识别需求的上限，高于它不会提升成功率。</summary>
    public int TargetFps { get; init; } = 30;
    /// <summary>只抓客户区里的这一块（null = 全客户区）。地图/家园任务可只抓局部，省 60% 带宽。</summary>
    public RectI? Region { get; init; }
    /// <summary>期望的输出像素格式。识别与回读都优先 Bgr24。</summary>
    public PixelFormat OutputFormat { get; init; } = PixelFormat.Bgr24;
    /// <summary>WGC 帧池容量。2 已足够“到达即取”，再大只是浪费内存。</summary>
    public int FramePoolSize { get; init; } = 2;
}

public sealed record CaptureStats(
    double Fps,
    long TotalFrames,
    long DroppedFrames,
    double LastFrameAgeMs,
    double CopyMs,
    CaptureMode Mode,
    CaptureFailure LastFailure,
    /// <summary>GPU→CPU 回读耗时（WGC 专用：CopySubresourceRegion + Map）。</summary>
    double ReadbackMs = 0,
    /// <summary>像素打包耗时（WGC 专用：BGRA→BGR24）。</summary>
    double PackMs = 0)
{
    public static readonly CaptureStats Empty =
        new(0, 0, 0, 0, 0, CaptureMode.Wgc, CaptureFailure.None);
}

/// <summary>
/// 采集源统一接口。实现方只负责“把最新一帧放进池里”，不做任何识别与等待。
/// </summary>
public interface IFrameSource : IDisposable
{
    CaptureMode Mode { get; }

    bool TryStart(nint windowHandle, CaptureOptions options, out CaptureFailure failure);

    /// <summary>
    /// 运行期热更新配置（SetConfig）。实现方必须自己保证线程安全，且只改变“之后的行为”，
    /// 不做重启采集线程这种重动作——否则一次调参就要丢一段采集。返回 false 表示采集未在运行。
    /// </summary>
    bool ApplyOptions(CaptureOptions options);

    /// <summary>当前生效的配置（SetConfig 要在此基础上叠加补丁）。</summary>
    CaptureOptions Options { get; }

    /// <summary>是否正在采集（未 Start 或已 Stop 为 false）。</summary>
    bool IsRunning { get; }

    /// <summary>暂停采集：停掉出帧（fps 归零、帧不再变新），Resume 后继续。与任务暂停配套使用。</summary>
    void SetPaused(bool paused);

    void Stop();

    bool TryGetLatest(out FrameLease frame);

    CaptureStats Snapshot();

    /// <summary>
    /// 距上次「确认这帧仍代表当前画面」的毫秒数。发布即确认；WGC 在画面静止时会由采集线程
    /// 周期打确认点（心跳），因此它可以一直很小，而 <see cref="FrameMeta.TimestampTicks"/> 记的是
    /// “这帧的内容是什么时候采到的”，可能已经很大。任务读帧/点帧的新鲜度看这个值；
    /// 中断判定与开闸仍看真帧帧龄（防止采集卡死被心跳掩盖）。
    /// </summary>
    double FrameConfirmAgeMs { get; }

    /// <summary>窗口客户区（屏幕坐标，物理像素）。用于把识别结果换算成点击坐标。</summary>
    RectI ClientRect { get; }
}
