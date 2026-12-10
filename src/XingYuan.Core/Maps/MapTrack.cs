namespace XingYuan.Core.Maps;

/// <summary>出屏贴边箭头：<see cref="Point"/> 是画布坐标，<see cref="AngleDegrees"/> 是屏幕方向角（0 度朝右、顺时针）。</summary>
public readonly record struct MapEdgeAnchor(Vec2 Point, double AngleDegrees, bool Clamped);

/// <summary>路线追踪的一站：点名、名称与世界坐标（米）。</summary>
public sealed record MapRouteStop(string MarkerId, string Name, double WorldX, double WorldZ);

/// <summary>一次路线追踪的读数：走到第几站、离站多远、还剩多远、是否已经走完。</summary>
/// <remarks>
/// <c>AwaitingConfirm</c>：当前这一站是叠层站点，平面位置到了也不自动推进，等一次明确确认（P1-05）。
/// </remarks>
public readonly record struct MapRouteProgress(
    int Index,
    int Total,
    MapRouteStop? Stop,
    double DistanceMeters,
    bool Arrived,
    double RemainingMeters,
    bool Finished,
    bool AwaitingConfirm);

/// <summary>
/// 追踪用的纯计算：距离、出屏贴边、脉冲相位。
/// 不碰 WPF、不读文件，冒烟里可直接断言。
/// </summary>
public static class MapTrack
{
    /// <summary>到达半径（米）：进这个圈就当作「到了」。对方文档写的是 6 米，这里取同一口径。</summary>
    public const double DefaultArriveRadiusMeters = 6.0;

    /// <summary>两点的世界米距离。</summary>
    public static double DistanceMeters(double worldX1, double worldZ1, double worldX2, double worldZ2)
    {
        var dx = worldX2 - worldX1;
        var dz = worldZ2 - worldZ1;
        return Math.Sqrt((dx * dx) + (dz * dz));
    }

    /// <summary>
    /// 把目标点收进「视口内缩 <paramref name="margin"/> 的矩形」：目标在可视区内就原样返回（<c>Clamped=false</c>），
    /// 在区外就沿「视口中心 → 目标」这条射线打到矩形边上，箭头永远不出界。
    /// </summary>
    public static MapEdgeAnchor EdgeAnchor(
        MapView view, double width, double height, double pixelX, double pixelY, double margin = 18)
    {
        var screen = MapCanvasMath.PixelToScreen(pixelX, pixelY, view, width, height);
        var halfWidth = Math.Max(1, (width / 2.0) - margin);
        var halfHeight = Math.Max(1, (height / 2.0) - margin);
        var centerX = width / 2.0;
        var centerY = height / 2.0;
        var dx = screen.X - centerX;
        var dy = screen.Y - centerY;

        var angle = Math.Atan2(dy, dx) * 180.0 / Math.PI;
        if (Math.Abs(dx) <= halfWidth && Math.Abs(dy) <= halfHeight)
        {
            return new MapEdgeAnchor(new Vec2(screen.X, screen.Y), angle, false);
        }

        // 射线与内缩矩形求交：取两个方向上更早撞到的那条边。
        var t = double.PositiveInfinity;
        if (Math.Abs(dx) > 1e-9)
        {
            t = Math.Min(t, halfWidth / Math.Abs(dx));
        }

        if (Math.Abs(dy) > 1e-9)
        {
            t = Math.Min(t, halfHeight / Math.Abs(dy));
        }

        if (!double.IsFinite(t))
        {
            t = 1;
        }

        var point = new Vec2(centerX + (dx * t), centerY + (dy * t));
        return new MapEdgeAnchor(point, angle, true);
    }

    /// <summary>脉冲相位 0→1。定时器间隔与周期不同步，靠时间戳算，画面不抖。</summary>
    public static double PulsePhase(long nowMilliseconds, int periodMilliseconds)
    {
        if (periodMilliseconds <= 0)
        {
            return 0;
        }

        var remainder = nowMilliseconds % periodMilliseconds;
        if (remainder < 0)
        {
            remainder += periodMilliseconds;
        }

        return (double)remainder / periodMilliseconds;
    }
}

/// <summary>
/// 沿一串站点走：玩家进站点半径就算到站并自动推进；下一站若也在半径内就继续推进，
/// 避免「刚进圈又站在原地卡住」。走完置 <see cref="Finished"/>。
/// </summary>
public sealed class MapRouteTracker
{
    private readonly List<MapRouteStop> _stops;

    public MapRouteTracker(
        IEnumerable<MapRouteStop> stops,
        double arriveRadiusMeters = MapTrack.DefaultArriveRadiusMeters,
        IReadOnlySet<string>? confirmStops = null)
    {
        _stops = stops?.ToList() ?? new List<MapRouteStop>();
        ArriveRadiusMeters = arriveRadiusMeters > 0 ? arriveRadiusMeters : MapTrack.DefaultArriveRadiusMeters;
        _confirmStops = confirmStops;
    }

    /// <summary>叠层站点的 markerId：平面到了也不自动推进，必须等一次确认（P1-05）。</summary>
    private readonly IReadOnlySet<string>? _confirmStops;

    public IReadOnlyList<MapRouteStop> Stops => _stops;

    public double ArriveRadiusMeters { get; }

    /// <summary>当前站下标；走完时等于站点总数。</summary>
    public int Index { get; private set; }

    public bool Finished => Index >= _stops.Count;

    public MapRouteStop? Current => Finished ? null : _stops[Index];

    public int Total => _stops.Count;

    /// <summary>当前这一站是不是在等确认（叠层站点，平面到了不算到）。</summary>
    public bool AwaitingConfirm { get; private set; }

    /// <summary>喂一次玩家位置，返回最新读数（会在需要时自动推进，可能一次跳过多站）。</summary>
    /// <remarks>
    /// 叠层站点只在平面距离上到了，甲阶段又没有玩家高度，无法判断到底在不在同一层；
    /// 这类站停在这里等 <see cref="Confirm"/>，绝不因为「平面到了」就往下推（P1-05）。
    /// 确认只推进当前这一站：后续若也是叠层站，照样要再确认一次。
    /// </remarks>
    public MapRouteProgress Update(double worldX, double worldZ)
    {
        AwaitingConfirm = false;
        var arrived = false;
        while (!Finished)
        {
            var stop = _stops[Index];
            var distance = MapTrack.DistanceMeters(worldX, worldZ, stop.WorldX, stop.WorldZ);
            if (distance > ArriveRadiusMeters)
            {
                return new MapRouteProgress(
                    Index, Total, stop, distance, arrived, RemainingMeters(worldX, worldZ), false, false);
            }

            arrived = true;

            if (_confirmStops is not null && _confirmStops.Contains(stop.MarkerId))
            {
                AwaitingConfirm = true;
                return new MapRouteProgress(
                    Index, Total, stop, distance, arrived, RemainingMeters(worldX, worldZ), false, true);
            }

            Index++;
        }

        return new MapRouteProgress(Index, Total, null, 0, arrived, 0, true, false);
    }

    /// <summary>
    /// 确认停在当前这一站（界面上的「确认这一站」）。只推进一步，且仅当确实在等确认时才生效——
    /// 免得连点把后面的站一起跳过去。
    /// </summary>
    public bool Confirm()
    {
        if (!AwaitingConfirm || Finished)
        {
            return false;
        }

        AwaitingConfirm = false;
        Index++;
        return true;
    }

    /// <summary>从当前位置起，依次走到每一站再走完的总路程（米）。</summary>
    public double RemainingMeters(double worldX, double worldZ)
    {
        if (Finished)
        {
            return 0;
        }

        var total = 0.0;
        var lastX = worldX;
        var lastZ = worldZ;
        for (var i = Index; i < _stops.Count; i++)
        {
            total += MapTrack.DistanceMeters(lastX, lastZ, _stops[i].WorldX, _stops[i].WorldZ);
            lastX = _stops[i].WorldX;
            lastZ = _stops[i].WorldZ;
        }

        return total;
    }
}
