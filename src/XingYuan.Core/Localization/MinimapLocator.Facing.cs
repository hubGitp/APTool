using XingYuan.Core.Frames;
using XingYuan.Core.Vision;

namespace XingYuan.Core.Localization;

/// <summary>朝向估计与帧侧旋转采样。与主文件同属一个 partial 类，拆分只为守住单文件行数红线。</summary>
public sealed partial class MinimapLocator
{

    /// <summary>
    /// 朝向：小地图是「北向上」时，玩家箭头在屏幕上的转角就是世界朝向；
    /// 没有箭头模板时返回 0 并让 Confidence 不动——朝向缺失不编造，坐标仍然可用。
    /// 角度约定与 <see cref="Navigation.PurePursuit.HeadingOf"/> 一致：0° = +X，逆时针为正。
    /// </summary>
    public double EstimateFacingDegrees(FrameBuffer frame) => MatchFacing(frame).GetValueOrDefault();

    private double? MatchFacing(FrameBuffer frame)
    {
        if (_arrow is null) return null;

        Span<byte> grid = stackalloc byte[SceneAnchorSet.GridWidth * SceneAnchorSet.GridHeight];
        var (arrowMean, arrowStd) = MeanStd(_arrow.Gray);
        var best = 0.0;
        var bestAngle = 0.0;
        var step = Math.Max(1.0, _options.FacingStepDegrees);
        for (var angle = 0.0; angle < 360.0; angle += step)
        {
            FrameGrid.SampleRotated(frame, _arrow.ReferenceRect, angle, grid);
            var (mean, std) = MeanStd(grid);
            var score = Zncc(grid, mean, std, _arrow.Gray, arrowMean, arrowStd);
            if (score > best)
            {
                best = score;
                bestAngle = angle;
            }
        }

        return best >= 0.65 ? ScreenAngleToFacing(bestAngle) : null;
    }

    /// <summary>屏幕转角（0° = 屏幕向上，顺时针为正）换算成世界朝向角（0° = +X，逆时针为正）。</summary>
    public static double ScreenAngleToFacing(double screenDegrees)
    {
        var radians = screenDegrees * Math.PI / 180.0;
        return NormalizeDegrees(Navigation.PurePursuit.HeadingOf(new Vec2(Math.Sin(radians), -Math.Cos(radians))));
    }

    private static double NormalizeDegrees(double degrees)
    {
        var value = degrees % 360.0;
        if (value < 0) value += 360.0;
        // 360-1e-15 这种脏值（atan2 的符号噪声）不利于比较，等价归一成 0。
        return value >= 360.0 - 1e-9 ? 0.0 : value;
    }
}


/// <summary>帧侧旋转采样：与 <see cref="SceneAnchorSet.SampleInto"/> 同一套格点+梯度口径，只多了绕矩形中心的旋转。</summary>
public static class FrameGrid
{
    public static void SampleRotated(FrameBuffer frame, RectI referenceRect, double rotationDegrees, Span<byte> grid)
    {
        const int gw = SceneAnchorSet.GridWidth;
        const int gh = SceneAnchorSet.GridHeight;
        if (grid.Length < gw * gh) throw new ArgumentException("grid buffer too small", nameof(grid));

        var meta = frame.Meta;
        var span = frame.Span;
        var bpp = meta.BytesPerPixel;
        var stride = meta.Stride;
        var sx = meta.Width / 1920.0;
        var sy = meta.Height / 1080.0;
        var centerX = (referenceRect.X + referenceRect.Width * 0.5) * sx;
        var centerY = (referenceRect.Y + referenceRect.Height * 0.5) * sy;
        var cellX = referenceRect.Width * sx / gw;
        var cellY = referenceRect.Height * sy / gh;
        var (sin, cos) = Math.SinCos(rotationDegrees * Math.PI / 180.0);

        Span<double> points = stackalloc double[(gw + 1) * (gh + 1)];
        for (var py = 0; py <= gh; py++)
        {
            var oy = (py - gh * 0.5) * cellY;
            for (var px = 0; px <= gw; px++)
            {
                var ox = (px - gw * 0.5) * cellX;
                var x = (int)Math.Round(centerX + ox * cos - oy * sin);
                var y = (int)Math.Round(centerY + ox * sin + oy * cos);
                if (x < 0) x = 0;
                if (x >= meta.Width) x = meta.Width - 1;
                if (y < 0) y = 0;
                if (y >= meta.Height) y = meta.Height - 1;
                var offset = y * stride + x * bpp;
                points[py * (gw + 1) + px] = offset + bpp - 1 >= span.Length
                    ? 0
                    : meta.Format switch
                    {
                        PixelFormat.Gray8 => span[offset],
                        _ => 0.299 * span[offset + 2] + 0.587 * span[offset + 1] + 0.114 * span[offset],
                    };
            }
        }

        for (var gy = 0; gy < gh; gy++)
        {
            for (var gx = 0; gx < gw; gx++)
            {
                var p = points[gy * (gw + 1) + gx];
                var dx = points[gy * (gw + 1) + gx + 1] - p;
                var dy = points[(gy + 1) * (gw + 1) + gx] - p;
                grid[gy * gw + gx] = (byte)Math.Clamp(Math.Abs(dx) + Math.Abs(dy), 0, 255);
            }
        }
    }
}
