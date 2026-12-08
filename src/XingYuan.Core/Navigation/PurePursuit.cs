namespace XingYuan.Core.Navigation;

/// <summary>
/// 一步的控制输出。Forward/Strafe ∈ [-1,1] 映射到 W/S、A/D，YawDelta 交给鼠标转向。
/// 拆成“方向盘 + 视角”两路，是因为 3D 大世界里直连目标和角色朝向不是一回事。
/// </summary>
public readonly record struct SteeringCommand(
    double Forward,
    double Strafe,
    double YawDeltaDegrees,
    bool Arrived,
    int TargetIndex)
{
    /// <summary>转向优先：航向误差大时先转视角，不前进，避免贴墙磨。</summary>
    public bool RotateOnly => Math.Abs(YawDeltaDegrees) > 55;
}

/// <summary>
/// 纯追踪（pure pursuit）：在折线上取“前瞻距离”对应的目标点，输出前进量、横移量和视角差。
/// 只用位置与朝向，不依赖任何游戏内状态，因此可以离线单测。
/// </summary>
public sealed class PurePursuit
{
    public PurePursuit(double lookaheadMeters = 5.0, double arriveRadius = 2.5)
    {
        LookaheadMeters = lookaheadMeters;
        ArriveRadius = arriveRadius;
    }

    public double LookaheadMeters { get; set; }

    public double ArriveRadius { get; set; }

    /// <summary>航向角（度）：0 = +X（东），逆时针为正，与游戏世界 x/z 一致。</summary>
    public static double HeadingOf(Vec2 direction) =>
        Math.Atan2(direction.Y, direction.X) * 180.0 / Math.PI;

    public static double NormalizeDegrees(double degrees)
    {
        while (degrees > 180) degrees -= 360;
        while (degrees < -180) degrees += 360;
        return degrees;
    }

    /// <param name="polyline">世界坐标折线（米）。</param>
    /// <param name="position">当前世界坐标。</param>
    /// <param name="facingDegrees">当前角色朝向（度）。</param>
    /// <param name="targetIndex">当前目标点索引，命中前瞻点后递增。</param>
    public SteeringCommand Compute(IReadOnlyList<Vec2> polyline, Vec2 position, double facingDegrees, int targetIndex)
    {
        if (polyline.Count == 0) return new SteeringCommand(0, 0, 0, true, 0);

        // 1) 找前瞻点：从当前目标点往后走，直到距离当前位置 ≥ lookahead。
        var index = Math.Clamp(targetIndex, 0, polyline.Count - 1);
        while (index < polyline.Count - 1 && Vec2.Distance(polyline[index], position) < LookaheadMeters)
        {
            index++;
        }

        // 2) 到达判定：以最后一个点为准，避免“路过中点就算完成”。
        var last = polyline[^1];
        if (Vec2.Distance(last, position) <= ArriveRadius)
        {
            return new SteeringCommand(0, 0, 0, true, polyline.Count - 1);
        }

        var target = polyline[index];
        var toTarget = target - position;
        var distance = toTarget.Length;
        if (distance < 1e-6) return new SteeringCommand(0, 0, 0, false, index);

        var targetHeading = HeadingOf(toTarget);
        var yawDelta = NormalizeDegrees(targetHeading - facingDegrees);

        // 3) 视角差太大时不前进：先转过去，否则会沿切线打转。
        if (Math.Abs(yawDelta) > 55)
        {
            return new SteeringCommand(0, 0, yawDelta, false, index);
        }

        var forward = Math.Clamp(Math.Cos(yawDelta * Math.PI / 180.0) * 1.4, 0, 1);
        // 距离过近时降低前进量，避免来回抖动。
        if (distance < LookaheadMeters * 0.4) forward = Math.Min(forward, 0.4);

        var strafe = Math.Clamp(yawDelta / 45.0, -1, 1) * 0.6;

        return new SteeringCommand(forward, strafe, yawDelta, false, index);
    }
}
