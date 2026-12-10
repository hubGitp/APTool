namespace XingYuan.Core.Overlay;

/// <summary>
/// 指引覆盖层用的相机姿态。纯数据：没有窗口、没有游戏、没有 WPF 也能量出来。
/// 坐标沿用全项目那一套：世界是 X/Z 平面（<see cref="Vec2.X"/> = 世界 x，<see cref="Vec2.Y"/> = 世界 z），
/// 角度沿用 <c>PurePursuit.HeadingOf</c> 的约定（0 度 = +X，逆时针为正），两处对不上就会“指引线指反”。
/// 视口宽高是 1920×1080 参考系（见 <c>Vision.Coordinates</c>），不是设备像素；
/// 设备像素由 <see cref="DpiScale"/> 一次性放大，所以三种 DPI 下的投影位置严格成比例。
/// </summary>
/// <param name="World">相机在 X/Z 平面的位置（米）。</param>
/// <param name="YawDegrees">朝向角（度）：0 = +X，逆时针为正。</param>
/// <param name="PitchDegrees">俯仰角（度）：0 = 平视，正值抬头，负值低头（游戏里通常是 -10 上下）。</param>
/// <param name="FovDegrees">水平视场角（度）。</param>
/// <param name="ViewportWidth">参考视口宽（1920×1080 参考系）。</param>
/// <param name="ViewportHeight">参考视口高。</param>
/// <param name="DpiScale">输出坐标的设备像素放大倍数（1.25 = 125%）。</param>
/// <param name="EyeHeightMeters">
/// 相机离地高度。世界点是地面点（高度 0），所以没有这个值就画不出“远近”与“俯仰”，
/// 折线才会在相机附近被底部边界裁断而不是糊成一整屏。
/// </param>
public readonly record struct CameraPose(
    Vec2 World,
    double YawDegrees,
    double PitchDegrees,
    double FovDegrees,
    int ViewportWidth,
    int ViewportHeight,
    double DpiScale = 1.0,
    double EyeHeightMeters = CameraPose.DefaultEyeHeightMeters)
{
    /// <summary>人物眼高（米）。只影响地面点的垂直投影，不影响水平方向的左右关系。</summary>
    public const double DefaultEyeHeightMeters = 1.6;

    /// <summary>合成相机的常用姿势：1920×1080 参考系、60 度水平视场、眼高 1.6 米。</summary>
    public static CameraPose Create(double x, double z, double yawDegrees, double pitchDegrees,
        double fovDegrees = 60, double dpiScale = 1.0)
        => new(new Vec2(x, z), yawDegrees, pitchDegrees, fovDegrees,
            ScreenProjection.ReferenceWidth, ScreenProjection.ReferenceHeight, dpiScale);
}

/// <summary>投影结果。<see cref="Behind"/> 与普通的“视锥外”分开，日志里才看得出“在背后”而不是算出个怪坐标。</summary>
public readonly record struct ProjectionResult(
    bool Visible,
    double ScreenX,
    double ScreenY,
    double DistanceMeters,
    bool Behind);

/// <summary>屏幕折线上的一个顶点（设备像素，已落在视口内）。</summary>
public readonly record struct ScreenVertex(double X, double Y, double DistanceMeters);

/// <summary>一段连续可见的屏幕折线。被相机平面或视口边界裁断后会拆成多段。</summary>
public sealed record ScreenPolyline(IReadOnlyList<ScreenVertex> Points)
{
    /// <summary>至少两个点才值得画（单点折线只有目标角标的意义）。</summary>
    public bool IsDrawable => Points.Count >= 2;
}

/// <summary>世界方向单位向量（右手系：X = 世界 x，Y = 竖直向上，Z = 世界 z）。</summary>
public readonly record struct WorldDirection(double X, double Y, double Z)
{
    public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);

    /// <summary>水平分量（X/Z 平面），“点哪走哪”要用的就是它。</summary>
    public Vec2 Planar => new(X, Z);
}

/// <summary>
/// 世界坐标 → 屏幕坐标。纯数学、无 WPF 依赖、AOT 友好，可以在没有窗口的环境里断言。
/// 相机模型：针孔投影 + 地面平面。世界点是地面上的点（高度 0），相机在 <see cref="CameraPose.EyeHeightMeters"/> 高处。
/// 水平方向 screenX = (0.5 - 0.5·(x/z)/tan(fov/2))·宽，
/// 所以“朝向左右两侧各 fov/2 的点”正好落在视口左右边缘（合成相机误差 &lt; 1px）。
/// </summary>
public static class ScreenProjection
{
    /// <summary>靠近相机到这一步就不再算“看得见”：防止 z≈0 时坐标炸到天边。</summary>
    public const double NearPlaneMeters = 0.1;

    /// <summary>参考系宽（与 <c>Vision.Coordinates.ScaleFrom1080p</c> 同一基准）。</summary>
    public const int ReferenceWidth = 1920;

    /// <summary>参考系高。</summary>
    public const int ReferenceHeight = 1080;

    /// <summary>相机参数是否可用。不可用时调用方要报出来，而不是画一条乱线。</summary>
    public static bool TryValidate(CameraPose camera, out string error)
    {
        if (camera.ViewportWidth <= 0 || camera.ViewportHeight <= 0)
        {
            error = "viewport-empty";
            return false;
        }

        if (!double.IsFinite(camera.FovDegrees) || camera.FovDegrees <= 1 || camera.FovDegrees >= 179)
        {
            error = "fov-out-of-range";
            return false;
        }

        if (!double.IsFinite(camera.PitchDegrees) || Math.Abs(camera.PitchDegrees) >= 90)
        {
            error = "pitch-out-of-range";
            return false;
        }

        if (!double.IsFinite(camera.YawDegrees))
        {
            error = "yaw-not-finite";
            return false;
        }

        if (!double.IsFinite(camera.EyeHeightMeters) || camera.EyeHeightMeters <= 0.05)
        {
            error = "eye-height-invalid";
            return false;
        }

        if (!double.IsFinite(camera.DpiScale) || camera.DpiScale <= 0)
        {
            error = "dpi-invalid";
            return false;
        }

        if (!double.IsFinite(camera.World.X) || !double.IsFinite(camera.World.Y))
        {
            error = "camera-position-invalid";
            return false;
        }

        error = string.Empty;
        return true;
    }

    /// <summary>单个世界点投影到屏幕。视锥外或背后时 <c>Visible=false</c>，背后另有 <c>Behind=true</c>。</summary>
    public static ProjectionResult TryProject(CameraPose camera, Vec2 world)
    {
        if (!TryFrame(camera, out var frame)) return default;

        var p = ToCamera(frame, camera, world);
        var distance = Math.Sqrt(p.X * p.X + p.Y * p.Y + p.Z * p.Z);
        var behind = p.Z <= 0;

        if (p.Z <= NearPlaneMeters)
        {
            return new ProjectionResult(false, double.NaN, double.NaN, distance, behind);
        }

        var ndcX = p.X / p.Z / frame.TanHalfH;
        var ndcY = p.Y / p.Z / frame.TanHalfV;
        var (screenX, screenY) = ToScreen(camera, ndcX, ndcY);
        var visible = Math.Abs(ndcX) <= 1.0 + 1e-9 && Math.Abs(ndcY) <= 1.0 + 1e-9;

        return new ProjectionResult(visible, screenX, screenY, distance, behind);
    }

    /// <summary>
    /// 世界折线投影成屏幕折线，**逐段裁剪**：穿过相机平面或越出视口的线段会被切断，
    /// 不会出现“从身前直接连到身后”那种横跨整屏的假线段。返回的每个顶点都已落在视口内（端点贴合边界）。
    /// </summary>
    public static IReadOnlyList<ScreenPolyline> ProjectPolyline(CameraPose camera, IReadOnlyList<Vec2> world)
    {
        if (world.Count == 0 || !TryFrame(camera, out var frame)) return Array.Empty<ScreenPolyline>();

        if (world.Count == 1)
        {
            var single = TryProject(camera, world[0]);
            return single.Visible
                ? new[] { new ScreenPolyline(new[] { new ScreenVertex(single.ScreenX, single.ScreenY, single.DistanceMeters) }) }
                : Array.Empty<ScreenPolyline>();
        }

        var runs = new List<ScreenPolyline>();
        List<ScreenVertex>? current = null;
        var openRun = false;

        for (var i = 1; i < world.Count; i++)
        {
            var a = ToCamera(frame, camera, world[i - 1]);
            var b = ToCamera(frame, camera, world[i]);

            if (!ClipSegment(a, b, frame.TanHalfH, frame.TanHalfV, out var t0, out var t1))
            {
                openRun = false;
                continue;
            }

            var start = Lerp(a, b, t0);
            var end = Lerp(a, b, t1);
            var startVertex = Project(frame, camera, start);
            var endVertex = Project(frame, camera, end);

            var joined = openRun && current is not null && t0 <= 1e-12;
            if (!joined)
            {
                current = new List<ScreenVertex>(2);
                runs.Add(new ScreenPolyline(current));
                current.Add(startVertex);
            }

            current!.Add(endVertex);
            openRun = t1 >= 1.0 - 1e-12;
        }

        if (runs.Count == 0) return Array.Empty<ScreenPolyline>();
        return runs;
    }

    /// <summary>
    /// 屏幕点 → 世界方向单位向量（相机空间射线转回世界）。和 <see cref="TryProject"/> 互逆，
    /// 用来做“点哪走哪”的一致性校验，也用来判断屏幕边缘的点到底指向哪。
    /// </summary>
    public static WorldDirection UnprojectDirection(CameraPose camera, double screenX, double screenY)
    {
        if (!TryFrame(camera, out var frame)) return default;

        var referenceX = screenX / camera.DpiScale;
        var referenceY = screenY / camera.DpiScale;
        var ndcX = 1.0 - 2.0 * referenceX / camera.ViewportWidth;
        var ndcY = 1.0 - 2.0 * referenceY / camera.ViewportHeight;

        var u = ndcX * frame.TanHalfH;
        var v = ndcY * frame.TanHalfV;

        // 相机空间里 z=1 的射线点，再换回世界基。
        var x = frame.Fx + u * frame.Rx + v * frame.Ux;
        var y = frame.Fy + u * frame.Ry + v * frame.Uy;
        var z = frame.Fz + u * frame.Rz + v * frame.Uz;
        var length = Math.Sqrt(x * x + y * y + z * z);
        return length < 1e-12 ? default : new WorldDirection(x / length, y / length, z / length);
    }

    /// <summary>
    /// 屏幕点 → 地面上的世界点（“点哪走哪”）。射线朝天（看不到地面）时返回 false。
    /// </summary>
    public static bool TryUnprojectGround(CameraPose camera, double screenX, double screenY, out Vec2 world)
    {
        world = camera.World;
        var direction = UnprojectDirection(camera, screenX, screenY);
        if (direction.Length < 1e-12 || direction.Y >= -1e-9) return false;

        var t = camera.EyeHeightMeters / -direction.Y;
        if (!double.IsFinite(t) || t <= 0) return false;

        world = new Vec2(camera.World.X + direction.X * t, camera.World.Y + direction.Z * t);
        return true;
    }

    // ===== 内部：相机基与裁剪 =====

    private readonly record struct Frame(
        double Fx, double Fy, double Fz,
        double Rx, double Ry, double Rz,
        double Ux, double Uy, double Uz,
        double TanHalfH, double TanHalfV);

    private readonly record struct CamPoint(double X, double Y, double Z);

    private static bool TryFrame(CameraPose camera, out Frame frame)
    {
        frame = default;
        if (!TryValidate(camera, out _)) return false;

        var yaw = camera.YawDegrees * Math.PI / 180.0;
        var pitch = camera.PitchDegrees * Math.PI / 180.0;
        var cy = Math.Cos(yaw);
        var sy = Math.Sin(yaw);
        var cp = Math.Cos(pitch);
        var sp = Math.Sin(pitch);

        // 前 / 右 / 上 三个世界基向量（右手系，Y 向上）。
        frame = new Frame(
            cy * cp, sp, sy * cp,
            -sy, 0, cy,
            -cy * sp, cp, -sy * sp,
            Math.Tan(camera.FovDegrees * Math.PI / 360.0),
            0);
        frame = frame with { TanHalfV = frame.TanHalfH * camera.ViewportHeight / camera.ViewportWidth };
        return true;
    }

    private static CamPoint ToCamera(in Frame frame, CameraPose camera, Vec2 world)
    {
        var dx = world.X - camera.World.X;
        var dy = -camera.EyeHeightMeters;
        var dz = world.Y - camera.World.Y;
        return new CamPoint(
            dx * frame.Rx + dy * frame.Ry + dz * frame.Rz,
            dx * frame.Ux + dy * frame.Uy + dz * frame.Uz,
            dx * frame.Fx + dy * frame.Fy + dz * frame.Fz);
    }

    private static CamPoint Lerp(CamPoint a, CamPoint b, double t)
        => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t);

    /// <summary>
    /// 把线段裁进视锥（近平面 + 左右上下四个面）。所有约束都是 t 的线性函数，
    /// 于是就是一次参数区间求交：t0 抬高下界、t1 压低上界，空区间即“整段不可见”。
    /// </summary>
    private static bool ClipSegment(CamPoint a, CamPoint b, double tanH, double tanV, out double t0, out double t1)
    {
        t0 = 0;
        t1 = 1;

        Span<double> from = stackalloc double[5];
        Span<double> to = stackalloc double[5];

        // 约束形如 g(t) >= 0。
        from[0] = a.Z - NearPlaneMeters;
        to[0] = b.Z - NearPlaneMeters;
        from[1] = tanH * a.Z - a.X;
        to[1] = tanH * b.Z - b.X;
        from[2] = tanH * a.Z + a.X;
        to[2] = tanH * b.Z + b.X;
        from[3] = tanV * a.Z - a.Y;
        to[3] = tanV * b.Z - b.Y;
        from[4] = tanV * a.Z + a.Y;
        to[4] = tanV * b.Z + b.Y;

        for (var i = 0; i < 5; i++)
        {
            var startValue = from[i];
            var endValue = to[i];
            if (startValue >= 0 && endValue >= 0) continue;
            if (startValue < 0 && endValue < 0) return false;

            var delta = endValue - startValue;
            if (Math.Abs(delta) < 1e-12) return false;

            var crossing = -startValue / delta;
            if (delta > 0)
            {
                if (crossing > t0) t0 = crossing;
            }
            else
            {
                if (crossing < t1) t1 = crossing;
            }

            if (t0 > t1) return false;
        }

        return t1 > t0;
    }

    /// <summary>裁剪后的端点投影，再夹进视口：端点因此严格贴合边界，不会差半像素。</summary>
    private static ScreenVertex Project(in Frame frame, CameraPose camera, CamPoint point)
    {
        var ndcX = point.X / point.Z / frame.TanHalfH;
        var ndcY = point.Y / point.Z / frame.TanHalfV;
        var (screenX, screenY) = ToScreen(camera, ndcX, ndcY);
        var distance = Math.Sqrt(point.X * point.X + point.Y * point.Y + point.Z * point.Z);
        return new ScreenVertex(
            Math.Clamp(screenX, 0, camera.ViewportWidth * camera.DpiScale),
            Math.Clamp(screenY, 0, camera.ViewportHeight * camera.DpiScale),
            distance);
    }

    /// <summary>归一化相机坐标 → 设备像素。不夹边界：夹边界只属于折线端点（见 <see cref="Project"/>）。</summary>
    private static (double X, double Y) ToScreen(CameraPose camera, double ndcX, double ndcY)
    {
        var width = camera.ViewportWidth * camera.DpiScale;
        var height = camera.ViewportHeight * camera.DpiScale;
        return ((0.5 - 0.5 * ndcX) * width, (0.5 - 0.5 * ndcY) * height);
    }
}
