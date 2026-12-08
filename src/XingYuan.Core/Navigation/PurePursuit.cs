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
/// 纯追踪（pure pursuit）：在折线上投影出当前位置，再沿折线前进 lookahead 得到目标点，
/// 输出前进量、横移量和视角差。只用位置与朝向，不依赖任何游戏内状态，因此可以离线单测。
/// 到达判定按“当前目标索引”逐点判断，调用方命中后自行递增索引（路线上的交互点同样是终点）。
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
    /// <param name="targetIndex">当前目标点索引；到达后由调用方递增。</param>
    public SteeringCommand Compute(IReadOnlyList<Vec2> polyline, Vec2 position, double facingDegrees, int targetIndex)
    {
        if (polyline.Count == 0) return new SteeringCommand(0, 0, 0, true, 0);

        var index = Math.Clamp(targetIndex, 0, polyline.Count - 1);

        // 逐点到达：交互点/传送点也是终点，不能只看折线最后一个点。
        if (Vec2.Distance(polyline[index], position) <= ArriveRadius)
        {
            return new SteeringCommand(0, 0, 0, true, index);
        }

        var lookaheadPoint = LookaheadPoint(polyline, index, position, LookaheadMeters);
        var toTarget = lookaheadPoint - position;
        var distance = toTarget.Length;
        if (distance < 1e-6)
        {
            // 投影点与自身重合（站在线上但还离目标点远）：保持当前朝向小步前进，避免原地打转。
            return new SteeringCommand(0.3, 0, 0, false, index);
        }

        var targetHeading = HeadingOf(toTarget);
        var yawDelta = NormalizeDegrees(targetHeading - facingDegrees);

        // 航向误差太大时不前进：先转过去，否则会沿切线打转。
        if (Math.Abs(yawDelta) > 55)
        {
            return new SteeringCommand(0, 0, yawDelta, false, index);
        }

        var forward = Math.Clamp(Math.Cos(yawDelta * Math.PI / 180.0) * 1.4, 0, 1);
        var strafe = Math.Clamp(yawDelta / 45.0, -1, 1) * 0.6;

        return new SteeringCommand(forward, strafe, yawDelta, false, index);
    }

    /// <summary>
    /// 沿折线取前瞻点：先把当前位置投影到 [fromIndex, 末尾] 这一段，再向前走 lookahead 米。
    /// 旧实现按“顶点到角色的直线距离”推进，在长直段上会原地打转甚至朝反方向走。
    /// </summary>
    public static Vec2 LookaheadPoint(IReadOnlyList<Vec2> polyline, int fromIndex, Vec2 position, double lookahead)
    {
        var count = polyline.Count;
        if (count == 0) return position;
        if (count == 1) return polyline[0];

        var start = Math.Clamp(fromIndex, 0, count - 1);

        // 1) 在 [start, 末尾] 内找最近段并投影
        var bestDistance = double.MaxValue;
        var bestPoint = polyline[start];
        var bestSegment = start == count - 1 ? count - 1 : start;

        for (var i = start; i < count - 1; i++)
        {
            var a = polyline[i];
            var b = polyline[i + 1];
            var ab = b - a;
            var lengthSquared = ab.LengthSquared;
            var t = lengthSquared > 1e-9
                ? Math.Clamp(Vec2.Dot(position - a, ab) / lengthSquared, 0, 1)
                : 0;
            var p = a + ab * t;
            var d = Vec2.Distance(p, position);
            if (d < bestDistance)
            {
                bestDistance = d;
                bestPoint = p;
                bestSegment = i;
            }
        }

        // 2) 从投影点沿折线前进 lookahead 米
        var cursor = bestPoint;
        var remaining = Math.Max(0, lookahead);
        for (var i = bestSegment + 1; i < count; i++)
        {
            var segmentLength = Vec2.Distance(cursor, polyline[i]);
            if (segmentLength >= remaining)
            {
                return cursor + (polyline[i] - cursor).Normalized() * remaining;
            }

            remaining -= segmentLength;
            cursor = polyline[i];
        }

        return polyline[count - 1];
    }
}
