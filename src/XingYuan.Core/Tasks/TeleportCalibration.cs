namespace XingYuan.Core.Tasks;

/// <summary>
/// 地图视图 → 世界的相似变换：<c>pixel = scale·R(θ)·world + offset</c>。
/// 地图可缩放可旋转，所以只有相似变换这一种形态；θ 顺手吸收 y 轴朝向差，不额外加参数。
/// </summary>
public readonly record struct ViewTransform(double Scale, double RotationDegrees, double OffsetX, double OffsetY)
{
    public static readonly ViewTransform Identity = new(1, 0, 0, 0);

    public bool IsUsable => Scale > 1e-6 && double.IsFinite(Scale) && double.IsFinite(OffsetX) && double.IsFinite(OffsetY);

    public Vec2 ToPixel(Vec2 world)
    {
        var (cos, sin) = CosSin(RotationDegrees);
        return new Vec2(
            Scale * (cos * world.X - sin * world.Y) + OffsetX,
            Scale * (sin * world.X + cos * world.Y) + OffsetY);
    }

    public Vec2 ToWorld(Vec2 pixel)
    {
        var (cos, sin) = CosSin(RotationDegrees);
        var dx = (pixel.X - OffsetX) / Scale;
        var dy = (pixel.Y - OffsetY) / Scale;
        return new Vec2(cos * dx + sin * dy, -sin * dx + cos * dy);
    }

    /// <summary>两个变换的旋转差（度，取绝对值，已归一到 0~180）。</summary>
    public double RotationDeltaDegrees(ViewTransform other)
    {
        var delta = Math.Abs(Normalize(RotationDegrees) - Normalize(other.RotationDegrees));
        return delta > 180 ? 360 - delta : delta;
    }

    /// <summary>同一世界点在两个变换下的像素位移上界（用 offset 差 + 尺度差在最坏方向的贡献估计）。</summary>
    public double ShiftPixels(ViewTransform other, double worldRadius = 900)
    {
        var shift = Math.Sqrt((OffsetX - other.OffsetX) * (OffsetX - other.OffsetX) + (OffsetY - other.OffsetY) * (OffsetY - other.OffsetY));
        return shift + Math.Abs(Scale - other.Scale) * worldRadius;
    }

    private static (double Cos, double Sin) CosSin(double degrees)
    {
        var radians = degrees * Math.PI / 180.0;
        return (Math.Cos(radians), Math.Sin(radians));
    }

    private static double Normalize(double degrees)
    {
        var value = degrees % 360;
        return value < 0 ? value + 360 : value;
    }
}

/// <summary>
/// 一次标定的结论。<see cref="Transform"/> 在失败时是 <see cref="ViewTransform.Identity"/>，
/// 失败原因必是具名字面量（日志与断言都靠它）。
/// </summary>
public sealed record CalibrationReport(
    bool Ok,
    string? Reason,
    ViewTransform Transform,
    int Icons,
    double ResidualMeters,
    double MaxResidualMeters,
    string Detail = "")
{
    public static CalibrationReport Fail(string reason, int icons = 0, string detail = "") =>
        new(false, reason, ViewTransform.Identity, icons, double.PositiveInfinity, TeleportCalibration.DefaultMaxResidualMeters, detail);
}

/// <summary>
/// 地图视图自标定：把扫描到的图标像素与包里的传送点世界坐标配准成相似变换。
/// 只吃“图标 ↔ 世界点”这一对关系，不需要相机内参；残差用米算，阈值才有一致的物理含义。
/// </summary>
public static partial class TeleportCalibration
{
    /// <summary>3 个图标配准的残差上界（米）。1 米格网地图上 12 米已经偏出小半个屏幕。</summary>
    public const double DefaultMaxResidualMeters = 12;

    /// <summary>单次刷新允许的像素位移上界；超了说明这一拍扫到了错的簇。</summary>
    public const double MaxShiftPixels = 480;

    /// <summary>单次刷新允许的旋转变化上界（度）。</summary>
    public const double MaxRotationDeltaDegrees = 30;

    /// <summary>共线的判定：世界点/像素点的最大三角形面积占比低于它就算退化。</summary>
    public const double MinCollinearityRatio = 0.02;

    /// <summary>
    /// 配准。<paramref name="prior"/> 给上一拍的变换做初值并限制变化范围（拖拽后增量刷新用），
    /// 没给就从两簇质心与半径比猜一个初值。
    /// </summary>
    public static CalibrationReport Fit(
        IReadOnlyList<Vec2> pixels,
        IReadOnlyList<Vec2> world,
        ViewTransform? prior = null,
        double maxResidualMeters = DefaultMaxResidualMeters)
    {
        var icons = Math.Min(pixels.Count, world.Count);
        if (icons < 2) return CalibrationReport.Fail(TeleportReasons.CalibrationInsufficient, icons, $"icons={icons}");

        var pairs = Match(pixels, world, prior);
        if (pairs.Count < 2) return CalibrationReport.Fail(TeleportReasons.CalibrationInsufficient, pairs.Count, "matched<2");

        if (pairs.Count >= 3 && (IsCollinear(pairs, static p => p.Pixel) || IsCollinear(pairs, static p => p.World)))
        {
            return CalibrationReport.Fail(TeleportReasons.CalibrationDegenerate, pairs.Count, "collinear");
        }

        var transform = FitSimilarity(pairs);
        if (!transform.IsUsable) return CalibrationReport.Fail(TeleportReasons.CalibrationDegenerate, pairs.Count, "non-finite");

        if (prior is { } previous && previous.IsUsable)
        {
            if (transform.ShiftPixels(previous) > MaxShiftPixels
                || transform.RotationDeltaDegrees(previous) > MaxRotationDeltaDegrees)
            {
                return CalibrationReport.Fail(
                    TeleportReasons.CalibrationResidual, pairs.Count,
                    $"prior-locked shift={transform.ShiftPixels(previous):0.#}px rot={transform.RotationDeltaDegrees(previous):0.#}°");
            }
        }

        var residual = ResidualMeters(pairs, transform);
        if (residual > maxResidualMeters)
        {
            return new CalibrationReport(
                false, TeleportReasons.CalibrationResidual, transform, pairs.Count, residual, maxResidualMeters,
                $"residual={residual:0.##}m>max={maxResidualMeters:0.##}m");
        }

        return new CalibrationReport(true, null, transform, pairs.Count, residual, maxResidualMeters);
    }

    /// <summary>世界点 → 像素；变换不可用时返回 false（绝不返回 (0,0) 让人误以为在原点）。</summary>
    public static bool TryProject(ViewTransform transform, Vec2 world, out Vec2 pixel)
    {
        if (!transform.IsUsable)
        {
            pixel = default;
            return false;
        }

        pixel = transform.ToPixel(world);
        return true;
    }

    /// <summary>像素残差的米口径：像素距离 ÷ 尺度。</summary>
    public static double ResidualMeters(IReadOnlyList<MatchPair> pairs, ViewTransform transform)
    {
        if (pairs.Count == 0 || transform.Scale <= 1e-6) return double.PositiveInfinity;
        var sum = 0.0;
        foreach (var pair in pairs)
        {
            var projected = transform.ToPixel(pair.World);
            var dx = projected.X - pair.Pixel.X;
            var dy = projected.Y - pair.Pixel.Y;
            sum += Math.Sqrt(dx * dx + dy * dy);
        }

        return sum / pairs.Count / transform.Scale;
    }

    /// <summary>图标 ↔ 世界点的一对一贪心匹配（用初值猜位置，再按距离升序占坑）。</summary>
    public static IReadOnlyList<MatchPair> Match(IReadOnlyList<Vec2> pixels, IReadOnlyList<Vec2> world, ViewTransform? prior)
    {
        var pairs = new List<MatchPair>();
        if (pixels.Count == 0 || world.Count == 0) return pairs;

        var guess = prior is { IsUsable: true } ? prior.Value : SeedTransform(pixels, world);
        var used = new bool[pixels.Count];
        var candidates = new List<(int World, int Pixel, double Distance)>();
        for (var w = 0; w < world.Count; w++)
        {
            var projected = guess.ToPixel(world[w]);
            for (var p = 0; p < pixels.Count; p++)
            {
                var dx = projected.X - pixels[p].X;
                var dy = projected.Y - pixels[p].Y;
                candidates.Add((w, p, Math.Sqrt(dx * dx + dy * dy)));
            }
        }

        candidates.Sort(static (a, b) => a.Distance.CompareTo(b.Distance));
        var takenWorld = new bool[world.Count];
        foreach (var candidate in candidates)
        {
            if (takenWorld[candidate.World] || used[candidate.Pixel]) continue;
            takenWorld[candidate.World] = true;
            used[candidate.Pixel] = true;
            pairs.Add(new MatchPair(world[candidate.World], pixels[candidate.Pixel]));
        }

        return pairs;
    }

    /// <summary>最小二乘相似变换（复数形式：a = Σw'p'/Σ|w'|²，b = Σ(w'×p')/Σ|w'|²）。</summary>
    public static ViewTransform FitSimilarity(IReadOnlyList<MatchPair> pairs)
    {
        if (pairs.Count == 0) return ViewTransform.Identity;

        var worldMean = Mean(pairs, static p => p.World);
        var pixelMean = Mean(pairs, static p => p.Pixel);
        var num = 0.0;
        var cross = 0.0;
        var den = 0.0;
        foreach (var pair in pairs)
        {
            var wx = pair.World.X - worldMean.X;
            var wy = pair.World.Y - worldMean.Y;
            var px = pair.Pixel.X - pixelMean.X;
            var py = pair.Pixel.Y - pixelMean.Y;
            num += wx * px + wy * py;
            cross += wx * py - wy * px;
            den += wx * wx + wy * wy;
        }

        if (den < 1e-9) return ViewTransform.Identity;

        var a = num / den;
        var b = cross / den;
        var scale = Math.Sqrt(a * a + b * b);
        var rotation = Math.Atan2(b, a) * 180.0 / Math.PI;
        var (cos, sin) = (Math.Cos(rotation * Math.PI / 180.0), Math.Sin(rotation * Math.PI / 180.0));
        var offsetX = pixelMean.X - scale * (cos * worldMean.X - sin * worldMean.Y);
        var offsetY = pixelMean.Y - scale * (sin * worldMean.X + cos * worldMean.Y);
        return new ViewTransform(scale, rotation, offsetX, offsetY);
    }

    private static ViewTransform SeedTransform(IReadOnlyList<Vec2> pixels, IReadOnlyList<Vec2> world)
    {
        var worldMean = Mean(world);
        var pixelMean = Mean(pixels);
        var worldRadius = Radius(world, worldMean);
        var pixelRadius = Radius(pixels, pixelMean);
        var scale = worldRadius > 1e-6 ? pixelRadius / worldRadius : 1.0;
        if (scale <= 1e-6) scale = 1.0;
        return new ViewTransform(scale, 0, pixelMean.X - scale * worldMean.X, pixelMean.Y - scale * worldMean.Y);
    }

    private static Vec2 Mean(IReadOnlyList<Vec2> points)
    {
        if (points.Count == 0) return default;
        var sum = default(Vec2);
        foreach (var point in points) sum = new Vec2(sum.X + point.X, sum.Y + point.Y);
        return new Vec2(sum.X / points.Count, sum.Y / points.Count);
    }
}
