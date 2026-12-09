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
/// **不存在“DPI 缩放”这种合法偏差**（评审 1-2 第 M1 条）：Worker 在 Program.cs 里、任何窗口与
/// 采集调用之前就设了 <c>PerMonitorAwareV2</c>，所以 <c>GetClientRect</c> 拿到的已经是物理像素，
/// 与 WGC 的 <c>ContentSize</c> 同量纲。工程里那句注释写得很清楚：晚一步设 DPI 感知，
/// 就会变成“帧是 1920 宽、点击按 1536 算”。因此比值只要是 1.25/2.0 这类整数缩放，
/// 恰恰说明**item 抓的不是这个客户区**，必须响亮失败，不能放行成静默错位。
///
/// 做成纯函数是为了能单测：真跑一次 WGC 造不出“4:3 内容 + 16:9 客户区”这种组合。
/// </summary>
public static class CaptureGeometry
{
    /// <summary>
    /// 边框 + 标题栏允许占客户区的比例上限。
    /// 实测 1080p 窗口化：客户区 1280×720 的内容是 1296×759（宽 1.3%、高 5.4%）；
    /// 极端美化主题、高 DPI 缩放下边框的物理像素会变大，但仍在 25% 以内。
    /// </summary>
    public const double MaxBorderRatio = 0.25;

    /// <summary>
    /// 内容尺寸必须“装得下”客户区，且装得下的部分只能是窗口边框的量级。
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

        // 用 >= 而不是 >：1.25 倍恰恰是最容易被误当成“DPI 缩放”的那个比值，
        // 落在边界上必须判 mismatch，不能因为“正好等于 25%”就放行。
        var maxPadX = Math.Max(1, (int)Math.Ceiling(clientWidth * MaxBorderRatio));
        var maxPadY = Math.Max(1, (int)Math.Ceiling(clientHeight * MaxBorderRatio));
        if (contentWidth - clientWidth >= maxPadX || contentHeight - clientHeight >= maxPadY)
        {
            error = $"content-client-mismatch:content={contentWidth}x{contentHeight},client={clientWidth}x{clientHeight}";
            return false;
        }

        return true;
    }
}
