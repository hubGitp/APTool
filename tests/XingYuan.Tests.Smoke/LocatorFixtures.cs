using XingYuan.Core;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Localization;
using XingYuan.Core.Vision;

/// <summary>
/// 第 34 组（1-8 小地图定位）的合成世界：确定性底图 -> 标定 -> 按世界坐标渲染小地图 ROI 的帧。
/// 渲染口径与 <see cref="BasemapGrid.SampleInto"/> 逐字一致（ROI 相对中心 -> 底图像素 -> 旋转），
/// 否则「定位偏了」会被误判成定位器坏了。
/// </summary>
internal static class LocatorFixtures
{
    internal const int Width = 1920;
    internal const int Height = 1080;
    internal const int Stride = Width * 3;
    internal const int BasemapSize = 512;
    internal const double PxPerM = 2.0;
    internal const double OriginX = 1000.0;
    internal const double OriginZ = -500.0;

    internal static FrameMeta Meta(int sequence = 1)
        => new(sequence, Clock.NowTicks(), new RectI(0, 0, Width, Height), Width, Height, Stride, PixelFormat.Bgr24);

    /// <summary>
    /// 确定性地形纹理：两层 value noise（32px 大块 + 8px 细节）叠加，取值裁到 24..224。
    /// 与真实小地图一致——结构唯一但空间连续、相邻像素只差几级灰度；白噪声底图会把
    /// 「8px 粗步长 + 1px 精修」这套机制逼到失效，验的就不是定位器而是夹具了。
    /// </summary>
    internal static byte[] Texture(int seed, int size = BasemapSize)
    {
        var random = new Random(seed);
        var coarse = ValueNoise(random, size, 32);
        var fine = ValueNoise(random, size, 8);
        var gray = new byte[size * size];
        for (var i = 0; i < gray.Length; i++)
        {
            var value = 0.75 * coarse[i] + 0.25 * fine[i];
            gray[i] = (byte)Math.Clamp((int)Math.Round(24 + value * 200), 0, 255);
        }

        return gray;
    }

    /// <summary>双线性升采样的 value noise：每 cell 像素一个随机格点，格内 smoothstep 插值。</summary>
    private static double[] ValueNoise(Random random, int size, int cell)
    {
        var cells = size / cell + 2;
        var points = new double[cells * cells];
        for (var i = 0; i < points.Length; i++)
        {
            points[i] = random.NextDouble();
        }

        var field = new double[size * size];
        for (var y = 0; y < size; y++)
        {
            var gy = y / (double)cell;
            var y0 = (int)gy;
            var ty = SmoothStep(gy - y0);
            for (var x = 0; x < size; x++)
            {
                var gx = x / (double)cell;
                var x0 = (int)gx;
                var tx = SmoothStep(gx - x0);
                var top = points[y0 * cells + x0] * (1 - tx) + points[y0 * cells + x0 + 1] * tx;
                var bottom = points[(y0 + 1) * cells + x0] * (1 - tx) + points[(y0 + 1) * cells + x0 + 1] * tx;
                field[y * size + x] = top * (1 - ty) + bottom * ty;
            }
        }

        return field;
    }

    private static double SmoothStep(double t) => t * t * (3 - 2 * t);

    internal static MinimapBasemap Basemap(int seed = 20240611)
    {
        var gray = Texture(seed);
        return new MinimapBasemap(BasemapSize, BasemapSize, PxPerM, gray, LocatorCalibration.Sha256Hex(gray));
    }

    /// <summary>二峰底图：把 A(134,254) 处的整块 patch 原样复制到 B(390,254)，其余内容不动——用来验「歧义必须拒绝」。
    /// 两个中心刻意落在粗搜格点上（88+8k 的整数倍偏移），否则粗步长采样不到真位置，验的就不是歧义而是粗搜分辨率。</summary>
    internal static MinimapBasemap AmbiguousBasemap(int seed = 20240707)
    {
        var gray = Texture(seed);
        const int half = 118;
        for (var dy = -half; dy <= half; dy++)
        {
            for (var dx = -half; dx <= half; dx++)
            {
                gray[(254 + dy) * BasemapSize + (390 + dx)] = gray[(254 + dy) * BasemapSize + (134 + dx)];
            }
        }

        return new MinimapBasemap(BasemapSize, BasemapSize, PxPerM, gray, LocatorCalibration.Sha256Hex(gray));
    }

    /// <summary>标定：原点/比例/旋转固定，锚点世界坐标由同一变换反算（残差恒为 0，验的是「变换自洽」）。</summary>
    internal static LocatorCalibration Calibration(MinimapBasemap basemap, double rotationDegrees = 0)
    {
        var geometry = new LocatorCalibration
        {
            MapId = "synthetic",
            BasemapFile = "synthetic.gray",
            BasemapWidth = basemap.Width,
            BasemapHeight = basemap.Height,
            BasemapPxPerM = basemap.PxPerM,
            BasemapSha256 = basemap.Sha256,
            OriginX = OriginX,
            OriginZ = OriginZ,
            RotationDegrees = rotationDegrees,
        };

        var anchors = new List<CalibrationAnchor>();
        foreach (var (u, v) in new[] { (64.0, 64.0), (200.0, 64.0), (128.0, 200.0) })
        {
            var world = geometry.BasemapPixelToWorld(u, v);
            anchors.Add(new CalibrationAnchor(u, v, world.X, world.Y));
        }

        return geometry with { Anchors = anchors };
    }

    /// <summary>标定 JSON（字段名即契约，与 Parse/TryLoad 的读取一一对应）。</summary>
    internal static string Json(LocatorCalibration calibration)
    {
        var anchors = string.Join(",\n", calibration.Anchors.Select(a =>
            $"    {{ \"u\": {a.U:0.###}, \"v\": {a.V:0.###}, \"worldX\": {a.WorldX:0.######}, \"worldZ\": {a.WorldZ:0.######} }}"));
        var rect = calibration.MinimapRect;
        return $@"{{
  ""schema"": {calibration.Schema},
  ""mapId"": ""{calibration.MapId}"",
  ""basemap"": {{ ""file"": ""{calibration.BasemapFile}"", ""width"": {calibration.BasemapWidth}, ""height"": {calibration.BasemapHeight}, ""pxPerM"": {calibration.BasemapPxPerM:0.###}, ""sha256"": ""{calibration.BasemapSha256}"" }},
  ""world"": {{ ""originX"": {calibration.OriginX:0.###}, ""originZ"": {calibration.OriginZ:0.###}, ""rotationDegrees"": {calibration.RotationDegrees:0.###} }},
  ""minimap"": {{ ""rect"": [{rect.X}, {rect.Y}, {rect.Width}, {rect.Height}], ""discRatio"": {calibration.MinimapDiscRatio:0.###}, ""metersPerPixel"": {calibration.MinimapMetersPerPixel:0.###} }},
  ""anchors"": [
{anchors}
  ],
  ""maxResidualMeters"": {calibration.MaxResidualMeters:0.###}
}}";
    }

    /// <summary>按世界坐标渲染一帧：ROI 内每个像素按标定反算底图取样点，2x2 均值模拟真实降采样渲染。</summary>
    internal static FrameBuffer FrameAt(MinimapBasemap basemap, LocatorCalibration calibration, double worldX, double worldZ, int sequence = 1, int noise = 0)
    {
        var scratch = new FramePool(2);
        var buffer = scratch.Rent(Stride * Height) ?? throw new InvalidOperationException("帧池耗尽");
        Array.Clear(buffer.Pixels, 0, Stride * Height);

        var roi = calibration.MinimapRect;
        var center = calibration.WorldToBasemapPixel(worldX, worldZ);
        var patchPx = roi.Width * calibration.MinimapMetersPerPixel * basemap.PxPerM;
        var scale = patchPx / roi.Width;
        var (sin, cos) = Math.SinCos(calibration.RotationDegrees * Math.PI / 180.0);
        var random = new Random(noise == 0 ? 0 : 99173);

        for (var y = 0; y <= roi.Height; y++)
        {
            // 角点对齐（不加 0.5）：32x18 采样器取的是 ROI 的格点而不是像素中心，
            // 渲染时同口径对齐；且多画一列一行，因为格点包含 ROI 的右/下边界。
            var oy = (y - roi.Height * 0.5) * scale;
            var rowOffset = (roi.Y + y) * Stride + roi.X * 3;
            for (var x = 0; x <= roi.Width; x++)
            {
                var ox = (x - roi.Width * 0.5) * scale;
                var u = center.X + ox * cos - oy * sin;
                var v = center.Y + ox * sin + oy * cos;
                var value = basemap.Gray[
                    Math.Clamp((int)Math.Round(v), 0, basemap.Height - 1) * basemap.Width +
                    Math.Clamp((int)Math.Round(u), 0, basemap.Width - 1)];
                if (noise != 0) value = (byte)Math.Clamp(value + random.Next(-noise, noise + 1), 0, 255);
                var offset = rowOffset + x * 3;
                buffer.Pixels[offset] = value;
                buffer.Pixels[offset + 1] = value;
                buffer.Pixels[offset + 2] = value;
            }
        }

        scratch.Publish(buffer, Meta(sequence));
        return buffer;
    }

    private static byte Sample(MinimapBasemap basemap, double u, double v, double scale)
    {
        var radius = Math.Max(0.5, scale * 0.5);
        var sum = 0;
        for (var dy = -1; dy <= 1; dy++)
        {
            var y = Math.Clamp((int)Math.Round(v + dy * radius * 0.5), 0, basemap.Height - 1);
            for (var dx = -1; dx <= 1; dx++)
            {
                var x = Math.Clamp((int)Math.Round(u + dx * radius * 0.5), 0, basemap.Width - 1);
                sum += basemap.Gray[y * basemap.Width + x];
            }
        }

        return (byte)(sum / 9);
    }

    /// <summary>ROI 整体填充指定灰度（黑帧/纯色帧都靠它）。</summary>
    internal static FrameBuffer Uniform(int value, int sequence = 1)
    {
        var scratch = new FramePool(2);
        var buffer = scratch.Rent(Stride * Height) ?? throw new InvalidOperationException("帧池耗尽");
        Array.Clear(buffer.Pixels, 0, Stride * Height);

        var roi = LocatorCalibration.DefaultMinimapRect;
        for (var y = roi.Y; y < roi.Bottom; y++)
        {
            var rowOffset = y * Stride + roi.X * 3;
            for (var x = 0; x < roi.Width * 3; x++) buffer.Pixels[rowOffset + x] = (byte)value;
        }

        scratch.Publish(buffer, Meta(sequence));
        return buffer;
    }

    /// <summary>面板遮挡帧：底色均匀 + 0.2% 稀疏亮点（均值/对比度都过关，但梯度格几乎全平）。</summary>
    internal static FrameBuffer Panel(int sequence = 1)
    {
        var frame = Uniform(128, sequence);
        var random = new Random(424242);
        var roi = LocatorCalibration.DefaultMinimapRect;
        for (var i = 0; i < 120; i++)
        {
            var x = roi.X + random.Next(0, roi.Width);
            var y = roi.Y + random.Next(0, roi.Height);
            var offset = y * Stride + x * 3;
            var value = (byte)(i % 2 == 0 ? 30 : 230);
            frame.Pixels[offset] = value;
            frame.Pixels[offset + 1] = value;
            frame.Pixels[offset + 2] = value;
        }

        return frame;
    }

    /// <summary>把一帧 ROI 的 32x18 梯度格原样做成箭头模板（朝向自洽用例：模板=本身，最佳角必是 0）。</summary>
    internal static SceneAnchor ArrowOf(FrameBuffer frame)
    {
        var grid = new byte[SceneAnchorSet.GridWidth * SceneAnchorSet.GridHeight];
        SceneAnchorSet.SampleInto(frame, LocatorCalibration.DefaultMinimapRect, grid);
        return new SceneAnchor("test.arrow", LocatorCalibration.DefaultMinimapRect, grid);
    }
}