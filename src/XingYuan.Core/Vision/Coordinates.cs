using XingYuan.Core;
using XingYuan.Core.Frames;

namespace XingYuan.Core.Vision;

/// <summary>
/// 帧像素坐标 ↔ 屏幕坐标 的唯一换算入口。
/// 之前没有这一层，识别出来的坐标和 SendInput 用的坐标是两套（都当“客户区”用），
/// 一旦窗口不在 (0,0) 或带边框，点击就会偏（评审 P1-8）。
/// 约定：FrameMeta.ClientRect 是客户区的屏幕坐标；帧内像素 (px,py) 相对该矩形左上角。
/// </summary>
public static class Coordinates
{
    public static Vec2 FrameToScreen(FrameMeta meta, double px, double py)
        => new(meta.ClientRect.X + px, meta.ClientRect.Y + py);

    public static Vec2 FrameToScreen(RectI clientRect, double px, double py)
        => new(clientRect.X + px, clientRect.Y + py);

    /// <summary>屏幕坐标反推帧内像素（做“鼠标是否悬停在按钮上”这类自检时用）。</summary>
    public static Vec2 ScreenToFrame(RectI clientRect, double sx, double sy)
        => new(sx - clientRect.X, sy - clientRect.Y);

    /// <summary>16:9 判定。蓝原实机是 16:9；非 16:9 时所有按比例写死的 ROI 都会失准，必须报出来。</summary>
    public static bool IsStandardAspect(int width, int height, double tolerance = 0.02)
    {
        if (width <= 0 || height <= 0) return false;
        var expected = 16.0 / 9.0;
        return Math.Abs(width / (double)height - expected) <= tolerance;
    }

    /// <summary>把 ROI 收进帧边界，非法（空/越界）返回 Empty。</summary>
    public static RectI ClampRoi(RectI roi, int width, int height)
        => roi.Intersect(new RectI(0, 0, width, height));

    /// <summary>按帧尺寸把 16:9 基准 ROI（相对 1920x1080）缩放到当前分辨率。</summary>
    public static RectI ScaleFrom1080p(RectI roi, int width)
        => roi.Scale(width / 1920.0);
}
