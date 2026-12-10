using XingYuan.Core.Vision;

namespace XingYuan.Core.Localization;

/// <summary>
/// 底图灰度图（<c>match/&lt;mapId&gt;.gray</c>，8 位单通道、行优先、无文件头）。
/// Core 是 net10.0、不带图像解码器，所以 JPEG/PNG 一律在导入工具里解成灰度，
/// 运行时只做数组运算——与 SceneAnchorSet 的取向一致。
/// </summary>
public sealed class MinimapBasemap
{
    public const long MaxBytes = 64L * 1024 * 1024;
    private readonly byte[] _gray;

    public MinimapBasemap(int width, int height, double pxPerM, byte[] gray, string sha256 = "")
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "basemap size must be positive");
        if (gray.LongLength != (long)width * height)
        {
            throw new ArgumentException($"basemap gray must be {width}x{height}={width * height} bytes, got {gray.Length}", nameof(gray));
        }

        Width = width;
        Height = height;
        PxPerM = pxPerM;
        _gray = gray;
        Sha256 = sha256;
    }

    public int Width { get; }
    public int Height { get; }
    public double PxPerM { get; }
    public string Sha256 { get; }
    public ReadOnlySpan<byte> Gray => _gray;

    /// <summary>
    /// 按标定装载底图并校核 sha256。尺寸不符 → <c>calibration-degenerate:basemap-size</c>；
    /// 哈希不符 → <c>calibration-drift:basemap-sha256</c>（底图被替换过，标定必须重做）。
    /// </summary>
    public static bool TryLoad(string path, LocatorCalibration calibration, out MinimapBasemap? basemap, out string reason)
    {
        basemap = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            reason = LocatorReasons.Detail(LocatorReasons.CalibrationMissing, "basemap");
            return false;
        }

        byte[] bytes;
        try
        {
            var size = (long)calibration.BasemapWidth * calibration.BasemapHeight;
            using var file = File.OpenRead(path);
            if (calibration.BasemapWidth <= 0 || calibration.BasemapHeight <= 0 || size > MaxBytes || file.Length != size)
            {
                reason = LocatorReasons.Detail(LocatorReasons.CalibrationDegenerate, "basemap-size");
                return false;
            }

            bytes = new byte[(int)size];
            file.ReadExactly(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            reason = LocatorReasons.Detail(LocatorReasons.CalibrationMissing, "basemap-read");
            return false;
        }

        var sha = LocatorCalibration.Sha256Hex(bytes);
        if (!string.IsNullOrEmpty(calibration.BasemapSha256) &&
            !string.Equals(sha, calibration.BasemapSha256, StringComparison.OrdinalIgnoreCase))
        {
            reason = LocatorReasons.Detail(LocatorReasons.CalibrationDrift, "basemap-sha256");
            return false;
        }

        basemap = new MinimapBasemap(calibration.BasemapWidth, calibration.BasemapHeight, calibration.BasemapPxPerM, bytes, sha);
        reason = string.Empty;
        return true;
    }
}

/// <summary>
/// 从底图上按「补丁矩形」抽 32×18 梯度格。
/// 数学与 <see cref="SceneAnchorSet.SampleInto"/> 逐字一致（先取 (33×19) 个格点亮度，再取相邻差绝对值之和），
/// 只是把 ROI 换成「居中 + 可旋转 + 自定义像素尺寸」的补丁：两边同口径，ZNCC 才有意义。
/// </summary>
public static class BasemapGrid
{
    public static void SampleInto(
        MinimapBasemap basemap,
        double centerU,
        double centerV,
        double sizeU,
        double sizeV,
        double rotationDegrees,
        Span<byte> grid)
    {
        const int gw = SceneAnchorSet.GridWidth;
        const int gh = SceneAnchorSet.GridHeight;
        if (grid.Length < gw * gh) throw new ArgumentException("grid buffer too small", nameof(grid));

        var (sin, cos) = Math.SinCos(rotationDegrees * Math.PI / 180.0);
        var width = basemap.Width;
        var height = basemap.Height;
        var gray = basemap.Gray;
        var cellW = sizeU / gw;
        var cellH = sizeV / gh;

        Span<double> points = stackalloc double[(gw + 1) * (gh + 1)];
        for (var py = 0; py <= gh; py++)
        {
            var oy = (py - gh * 0.5) * cellH;
            for (var px = 0; px <= gw; px++)
            {
                var ox = (px - gw * 0.5) * cellW;
                var x = (int)Math.Round(centerU + ox * cos - oy * sin);
                var y = (int)Math.Round(centerV + ox * sin + oy * cos);
                if (x < 0) x = 0;
                if (x >= width) x = width - 1;
                if (y < 0) y = 0;
                if (y >= height) y = height - 1;
                points[py * (gw + 1) + px] = gray[y * width + x];
            }
        }

        for (var gy = 0; gy < gh; gy++)
        {
            for (var gx = 0; gx < gw; gx++)
            {
                var p = points[gy * (gw + 1) + gx];
                var dx = points[gy * (gw + 1) + gx + 1] - p;
                var dy = points[(gy + 1) * (gw + 1) + gx] - p;
                var magnitude = Math.Abs(dx) + Math.Abs(dy);
                grid[gy * gw + gx] = (byte)Math.Clamp(magnitude, 0, 255);
            }
        }
    }
}
