using XingYuan.Core.Frames;
using XingYuan.Core.Vision;

namespace XingYuan.Core.Localization;

/// <summary>健康判定结论。<see cref="Ok"/>=false 时 <see cref="Reason"/> 是 §4.5 的具名原因。</summary>
public readonly record struct MinimapHealthVerdict(bool Ok, string Reason, double Mean, double Std, double FlatRatio);

/// <summary>
/// 小地图 ROI 的健康判定（§4.4 步骤 1）。三种坏情况各给一条具名原因，绝不把「过暗」算成「低置信」：
/// 前者是环境/遮挡问题，后者才是匹配问题，混在一起会误导排障方向。
/// </summary>
public static class MinimapHealth
{
    /// <summary>圆盘内平均亮度低于它，就是过暗（夜晚/未加载）。</summary>
    public const double MinMean = 14.0;

    /// <summary>标准差低于它，说明 ROI 基本是纯色。</summary>
    public const double MinStd = 2.5;

    /// <summary>梯度格点里「无纹理」占比高于它，按被面板遮挡处理。</summary>
    public const double MaxFlatRatio = 0.75;

    /// <summary>无纹理判定：梯度幅度低于这个值算平坦。</summary>
    public const byte FlatGradient = 3;

    public static MinimapHealthVerdict Check(FrameBuffer frame, RectI referenceRect)
    {
        var meta = frame.Meta;
        var roi = Coordinates.ClampRoi(Coordinates.ScaleFrom1080p(referenceRect, meta.Width), meta.Width, meta.Height);
        if (roi.IsEmpty)
        {
            return new MinimapHealthVerdict(false, LocatorReasons.RoiOutOfFrame, 0, 0, 1);
        }

        var span = frame.Span;
        var bpp = meta.BytesPerPixel;
        var stride = meta.Stride;

        // 统计用稀疏采样：ROI 最多 236×236，按 ≤32×32 个采样点走一遍，够判亮度/对比度，又不为健康检查多花一次全图扫描。
        var stepX = Math.Max(1, roi.Width / 32);
        var stepY = Math.Max(1, roi.Height / 32);
        var count = 0;
        var sum = 0.0;
        var sumSquares = 0.0;
        for (var y = roi.Y; y < roi.Bottom; y += stepY)
        {
            var rowOffset = y * stride;
            for (var x = roi.X; x < roi.Right; x += stepX)
            {
                var offset = rowOffset + x * bpp;
                if (offset + bpp - 1 >= span.Length) continue;
                var luma = meta.Format switch
                {
                    PixelFormat.Gray8 => (double)span[offset],
                    _ => 0.299 * span[offset + 2] + 0.587 * span[offset + 1] + 0.114 * span[offset],
                };
                count++;
                sum += luma;
                sumSquares += luma * luma;
            }
        }

        if (count == 0)
        {
            return new MinimapHealthVerdict(false, LocatorReasons.RoiOutOfFrame, 0, 0, 1);
        }

        var mean = sum / count;
        var variance = Math.Max(0, sumSquares / count - mean * mean);
        var std = Math.Sqrt(variance);

        // 纹理密度走定位同一条采样口径（32×18 梯度格），保证「健康」与「能不能匹配」看的是同一批像素。
        Span<byte> grid = stackalloc byte[SceneAnchorSet.GridWidth * SceneAnchorSet.GridHeight];
        SceneAnchorSet.SampleInto(frame, referenceRect, grid);
        var flat = 0;
        foreach (var value in grid)
        {
            if (value <= FlatGradient) flat++;
        }

        var flatRatio = flat / (double)grid.Length;

        if (mean < MinMean)
        {
            return new MinimapHealthVerdict(false, LocatorReasons.TooDark, mean, std, flatRatio);
        }

        if (std < MinStd)
        {
            return new MinimapHealthVerdict(false, LocatorReasons.Detail(LocatorReasons.Occluded, "flat"), mean, std, flatRatio);
        }

        if (flatRatio > MaxFlatRatio)
        {
            return new MinimapHealthVerdict(false, LocatorReasons.Detail(LocatorReasons.Occluded, "panel"), mean, std, flatRatio);
        }

        return new MinimapHealthVerdict(true, string.Empty, mean, std, flatRatio);
    }
}
