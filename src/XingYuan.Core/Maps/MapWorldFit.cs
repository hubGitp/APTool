namespace XingYuan.Core.Maps;

/// <summary>
/// 世界坐标（米）到地图底图像素的仿射换算：<c>x = A·wx + B·wz + C</c>、<c>y = D·wx + E·wz + F</c>。
/// <para>
/// 为什么要拟合而不是写死：点位数据里每个点同时带底图像素（<c>x/y</c>）与世界米（<c>wx/wz</c>），
/// 二者出自同一套换算，但含缩放、旋转与平移，硬套「一米等于几像素」会整体偏。
/// 这里从点位本身解出六个系数，等于用数据自证换算关系，不抄任何第三方的标定文件。
/// </para>
/// </summary>
public sealed class MapWorldFit
{
    /// <summary>拟合至少要的样本数：少于这个数，六个系数没有约束力。</summary>
    public const int MinSamples = 8;

    /// <summary>残差上限（底图像素）：超了就说明这批点位与像素不是同一套换算，宁可报失败也不给错位置。</summary>
    public const double MaxResidualPixels = 3.0;

    private MapWorldFit(double a, double b, double c, double d, double e, double f, int samples, double residual)
    {
        A = a;
        B = b;
        C = c;
        D = d;
        E = e;
        F = f;
        SampleCount = samples;
        MaxResidualPixelsObserved = residual;
    }

    public double A { get; }

    public double B { get; }

    public double C { get; }

    public double D { get; }

    public double E { get; }

    public double F { get; }

    public int SampleCount { get; }

    /// <summary>拟合用到的样本里的最大残差（像素）。</summary>
    public double MaxResidualPixelsObserved { get; }

    /// <summary>世界米 → 底图像素。</summary>
    public Vec2 ToPixel(double worldX, double worldZ) =>
        new((A * worldX) + (B * worldZ) + C, (D * worldX) + (E * worldZ) + F);

    /// <summary>底图像素 → 世界米。行列式太小（退化）时返回 <c>null</c>，调用方按「没有换算」处理。</summary>
    public Vec2? ToWorld(double pixelX, double pixelY)
    {
        var determinant = (A * E) - (B * D);
        if (!double.IsFinite(determinant) || Math.Abs(determinant) < 1e-9)
        {
            return null;
        }

        var dx = pixelX - C;
        var dy = pixelY - F;
        return new Vec2(
            ((dx * E) - (B * dy)) / determinant,
            ((A * dy) - (dx * D)) / determinant);
    }

    /// <summary>
    /// 用点位样本解六个系数。失败时 <paramref name="fit"/> 为 <c>null</c>，<paramref name="reason"/> 是中文原因。
    /// </summary>
    public static bool TryFit(
        IReadOnlyList<MapDisplayMarker>? markers, out MapWorldFit? fit, out string reason) =>
        TryFit(markers, MaxResidualPixels, MaxSamples, out fit, out reason);

    /// <summary>限制参与拟合的样本上限：四千多个点全算没必要，均匀抽样已足够稳定。</summary>
    public const int MaxSamples = 512;

    public static bool TryFit(
        IReadOnlyList<MapDisplayMarker>? markers, double maxResidualPixels, out MapWorldFit? fit, out string reason) =>
        TryFit(markers, maxResidualPixels, MaxSamples, out fit, out reason);

    public static bool TryFit(
        IReadOnlyList<MapDisplayMarker>? markers, double maxResidualPixels, int maxSamples,
        out MapWorldFit? fit, out string reason)
    {
        fit = null;
        if (markers is null || markers.Count < MinSamples)
        {
            reason = $"样本不足（{markers?.Count ?? 0} 个，至少 {MinSamples} 个）";
            return false;
        }

        var step = Math.Max(1, markers.Count / Math.Max(MinSamples, maxSamples));
        var samples = new List<MapDisplayMarker>(Math.Min(markers.Count, Math.Max(MinSamples, maxSamples)));
        for (var i = 0; i < markers.Count && samples.Count < Math.Max(MinSamples, maxSamples); i += step)
        {
            var marker = markers[i];
            if (double.IsFinite(marker.WorldX) && double.IsFinite(marker.WorldZ)
                && double.IsFinite(marker.X) && double.IsFinite(marker.Y))
            {
                samples.Add(marker);
            }
        }

        if (samples.Count < MinSamples)
        {
            reason = $"可用样本不足（{samples.Count} 个，至少 {MinSamples} 个）";
            return false;
        }

        // 正规方程：Normal · [A,B,C]ᵀ = [Σwx·x, Σwz·x, Σx]ᵀ，y 用同一套 Normal。
        double sxx = 0, sxz = 0, sx = 0, szz = 0, sz = 0, n = 0;
        double rxx = 0, rxz = 0, rx0 = 0, ryx = 0, ryz = 0, ry0 = 0;
        foreach (var sample in samples)
        {
            double wx = sample.WorldX, wz = sample.WorldZ;
            sxx += wx * wx;
            sxz += wx * wz;
            sx += wx;
            szz += wz * wz;
            sz += wz;
            n += 1;
            rxx += wx * sample.X;
            rxz += wz * sample.X;
            rx0 += sample.X;
            ryx += wx * sample.Y;
            ryz += wz * sample.Y;
            ry0 += sample.Y;
        }

        if (!Solve3(sxx, sxz, sx, sxz, szz, sz, sx, sz, n, rxx, rxz, rx0, out var a, out var b, out var c)
            || !Solve3(sxx, sxz, sx, sxz, szz, sz, sx, sz, n, ryx, ryz, ry0, out var d, out var e, out var f))
        {
            reason = "样本退化（点位几乎共线，解不出换算）";
            return false;
        }

        var worst = 0.0;
        foreach (var sample in samples)
        {
            var px = (a * sample.WorldX) + (b * sample.WorldZ) + c;
            var py = (d * sample.WorldX) + (e * sample.WorldZ) + f;
            worst = Math.Max(worst, Math.Sqrt(((px - sample.X) * (px - sample.X)) + ((py - sample.Y) * (py - sample.Y))));
        }

        if (!double.IsFinite(worst) || worst > maxResidualPixels)
        {
            reason = $"拟合残差过大（最差 {worst:0.##} 像素，上限 {maxResidualPixels:0.##}）";
            return false;
        }

        fit = new MapWorldFit(a, b, c, d, e, f, samples.Count, worst);
        reason = string.Empty;
        return true;
    }

    /// <summary>三阶对称方程组（克拉默法则）。退化时返回 false。</summary>
    private static bool Solve3(
        double m00, double m01, double m02,
        double m10, double m11, double m12,
        double m20, double m21, double m22,
        double r0, double r1, double r2,
        out double x0, out double x1, out double x2)
    {
        x0 = x1 = x2 = 0;
        var det = Det3(m00, m01, m02, m10, m11, m12, m20, m21, m22);
        // 阈值按矩阵量级缩放：世界坐标是几百米，像素是四千，绝对阈值会误判。
        var scale = Math.Max(1.0, Math.Abs(m00) + Math.Abs(m11) + Math.Abs(m22));
        if (!double.IsFinite(det) || Math.Abs(det) < 1e-9 * scale * scale)
        {
            return false;
        }

        x0 = Det3(r0, m01, m02, r1, m11, m12, r2, m21, m22) / det;
        x1 = Det3(m00, r0, m02, m10, r1, m12, m20, r2, m22) / det;
        x2 = Det3(m00, m01, r0, m10, m11, r1, m20, m21, r2) / det;
        return double.IsFinite(x0) && double.IsFinite(x1) && double.IsFinite(x2);
    }

    private static double Det3(
        double m00, double m01, double m02,
        double m10, double m11, double m12,
        double m20, double m21, double m22) =>
        (m00 * ((m11 * m22) - (m12 * m21)))
        - (m01 * ((m10 * m22) - (m12 * m20)))
        + (m02 * ((m10 * m21) - (m11 * m20)));
}
