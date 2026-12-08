namespace MapApp;

/// <summary>
/// 视口裁剪窗口的纯计算（不依赖 WPF，tests\ViewCullQuick 可直接断言）。
/// 图标只画落在裁剪窗口内的点位，而窗口用的是「上次重建那一刻」的视图；
/// 视图一旦移动就必须判定要不要重建，否则新进视野的点位永远不会被画出来。
/// </summary>
internal static class ViewCull
{
    /// <summary>裁剪窗口的屏幕边距（屏幕像素）：留给图标半径、层级箭头与脉冲环。</summary>
    /// <remarks>
    /// 可写：快捷设置里的图标大小档位会把它抬到 max(30, 当前图标像素)，图标放大后边距不跟着涨，
    /// 边缘图标就会重新被裁掉一半。默认 30 与历史口径一致。
    /// </remarks>
    public static double MarginPx { get; set; } = 30;

    /// <summary>重建阈值（屏幕像素）：固定 22.5，不随 MarginPx 变化，避免放大图标时重绘变得过于频繁。</summary>
    public const double DriftPx = 22.5;

    /// <summary>地图坐标下的矩形。不引 System.Windows.Rect，才能脱离 WPF 单测。</summary>
    public readonly record struct Box(double MinX, double MinY, double MaxX, double MaxY)
    {
        public double Width => MaxX - MinX;
        public double Height => MaxY - MinY;
        public bool IsEmpty => !(Width > 0) || !(Height > 0);
        public bool Contains(double x, double y) => x >= MinX && x <= MaxX && y >= MinY && y <= MaxY;
    }

    /// <summary>
    /// 屏幕可见范围换算成地图坐标包围盒。marginPx 是屏幕像素，这里只除一次 zoom；
    /// 调用方不要再自己除以缩放，否则边距会被缩小成 margin/zoom 屏幕像素（高倍下几乎为零）。
    /// 视口未就绪时返回空 Box。
    /// </summary>
    public static Box Compute(double mapSize, double w, double h, double zoom,
        double offX, double offY, double marginPx)
    {
        if (!(mapSize > 0) || !(w > 0) || !(h > 0) || !(zoom > 0)) return default;
        double cx = w / 2 + offX, cy = h / 2 + offY;
        return new Box(
            (-marginPx - cx) / zoom + mapSize / 2,
            (-marginPx - cy) / zoom + mapSize / 2,
            (w + marginPx - cx) / zoom + mapSize / 2,
            (h + marginPx - cy) / zoom + mapSize / 2);
    }

    /// <summary>视图漂移超过固定阈值就该重建：剩余余量保证新露出的边条仍在裁剪窗口内。</summary>
    public static bool NeedsRebuild(double driftPx) => Math.Abs(driftPx) > DriftPx;
}