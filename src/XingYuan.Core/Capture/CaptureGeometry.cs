namespace XingYuan.Core.Capture;

/// <summary>
/// 采集几何的纯判定：WGC 报的“内容尺寸”和窗口客户区尺寸必须是同一块画面的两种说法。
///
/// 为什么要有这条硬校验（评审-1-1 P1-2）：内容尺寸是 item 的尺寸（含窗口边框），客户区更小，
/// 两者的差就是边框/标题栏。这个差一旦离谱，说明**抓到的不是这个客户区的画面**，
/// 按内容尺寸裁出来的帧是错位的；以前这种帧会被静默裁一块继续发出去，任务拿它算的坐标
/// 就整体偏移，只表现为“点击莫名偏了”。宁可响亮失败（<see cref="CaptureFailure.GeometryChanged"/>
/// + 明确错误串），也不静默裁错。
///
/// 但“差得离谱”有两种合法来源，必须放行（评审 1-2 第 4 条）：
/// 1. 边框/标题栏：1080p 窗口化实测客户区 1280×720 对应内容 1296×759（宽 1.3%、高 5.4%）；
/// 2. **DPI 缩放**：Worker 是不感知 DPI 的控制台进程，`GetClientRect` 会被系统虚拟化成逻辑像素，
///    而 WGC 的内容尺寸是物理像素。125% 缩放下 1280×720 的客户区对应 1600×900 的内容，
///    差 25%——把这种帧全丢掉，用户看到的就是“采集起来了但一帧都没有”。
///
/// 所以判据是「要么只差一个边框的量级，要么正好是整数 DPI 缩放」。做成纯函数是为了能单测：
/// 真跑一次 WGC 造不出“4:3 内容 + 16:9 客户区”这种组合。
/// </summary>
public static class CaptureGeometry
{
    /// <summary>边框 + 标题栏允许占客户区的比例上限。超过 25% 且不构成整数 DPI 缩放，就一定不是边框。</summary>
    public const double MaxBorderRatio = 0.25;

    /// <summary>Windows 常见 DPI 缩放档位（125%–300%）。100% 由“边框量级”那条覆盖。</summary>
    private static readonly double[] DpiScales = { 1.25, 1.5, 1.75, 2.0, 2.25, 2.5, 3.0 };

    /// <summary>DPI 缩放比对的相对容差（取整误差 + 边框）。</summary>
    private const double ScaleTolerance = 0.03;

    /// <summary>
    /// 内容尺寸必须“装得下”客户区，且差的部分只能是窗口边框或整数倍 DPI 缩放。
    /// 返回 false 时 <paramref name="error"/> 是可直接写进日志与状态的错误串。
    /// </summary>
    public static bool TryCheckContentClient(int contentWidth, int contentHeight, int clientWidth, int clientHeight, out string error)
    {
        error = string.Empty;
        if (contentWidth <= 0 || contentHeight <= 0 || clientWidth <= 0 || clientHeight <= 0)
        {
            error = $"content-client-invalid:content={contentWidth}x{contentHeight},client={clientWidth}x{clientHeight}";
            return false;
        }

        // 客户区比内容还大：内容根本装不下客户区，裁剪偏移必然错。
        if (contentWidth < clientWidth || contentHeight < clientHeight)
        {
            error = $"content-client-mismatch:content={contentWidth}x{contentHeight},client={clientWidth}x{clientHeight}";
            return false;
        }

        // 1) 只差一个边框的量级：正常窗口。
        var maxPadX = Math.Max(1, (int)Math.Ceiling(clientWidth * MaxBorderRatio));
        var maxPadY = Math.Max(1, (int)Math.Ceiling(clientHeight * MaxBorderRatio));
        if (contentWidth - clientWidth <= maxPadX && contentHeight - clientHeight <= maxPadY)
        {
            return true;
        }

        // 2) 整数 DPI 缩放：不感知 DPI 的进程被系统虚拟化过，属于正常现象，不是几何错乱。
        foreach (var scale in DpiScales)
        {
            if (WithinScale(contentWidth, clientWidth * scale) && WithinScale(contentHeight, clientHeight * scale))
            {
                return true;
            }
        }

        error = $"content-client-mismatch:content={contentWidth}x{contentHeight},client={clientWidth}x{clientHeight}";
        return false;
    }

    private static bool WithinScale(int content, double expected)
    {
        var tolerance = Math.Max(2.0, expected * ScaleTolerance);
        return Math.Abs(content - expected) <= tolerance;
    }
}
