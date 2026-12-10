using XingYuan.Core;
using XingYuan.Core.Maps;

/// <summary>
/// C2 追踪断言：世界米↔底图像素的仿射拟合、出屏贴边、脉冲相位、路线到达推进。
/// 全部用现场造的样本，不依赖任何外部参考产品数据（CI 上没有那份数据）。
/// </summary>
internal static class MapTrackAssertions
{
    private const int ViewWidth = 800;
    private const int ViewHeight = 600;

    public static void Run(Action<bool, string> check)
    {
        FitRoundTrip(check);
        FitFailures(check);
        Distances(check);
        EdgeAnchors(check);
        Pulses(check);
        Routes(check);
    }

    /// <summary>造一批「世界米 → 像素」完全按给定仿射走的样本。</summary>
    private static List<MapDisplayMarker> Samples(
        double a, double b, double c, double d, double e, double f, int count = 60, double jitter = 0)
    {
        var random = new Random(20240607);
        var markers = new List<MapDisplayMarker>(count);
        for (var i = 0; i < count; i++)
        {
            // 世界坐标铺开到 ±600 米，避免样本挤在一处让方程退化。
            var worldX = ((i % 10) * 130.0) - 600.0;
            var worldZ = ((i / 10) * 110.0) - 300.0;
            var pixelX = (a * worldX) + (b * worldZ) + c;
            var pixelY = (d * worldX) + (e * worldZ) + f;
            if (jitter > 0)
            {
                pixelX += (random.NextDouble() - 0.5) * jitter * 2;
                pixelY += (random.NextDouble() - 0.5) * jitter * 2;
            }

            markers.Add(new MapDisplayMarker(
                Id: (i + 1).ToString(), Category: 1, Sub: 1, Name: $"点{i + 1}",
                X: pixelX, Y: pixelY, WorldX: worldX, WorldZ: worldZ));
        }

        return markers;
    }

    private static void FitRoundTrip(Action<bool, string> check)
    {
        // 0.5 像素/米、带旋转与平移——真实数据就长这样，硬套「一米几像素」会偏。
        const double a = 0.47;
        const double b = -0.17;
        const double c = 2048;
        const double d = 0.17;
        const double e = 0.47;
        const double f = 2048;
        var markers = Samples(a, b, c, d, e, f);

        check(MapWorldFit.TryFit(markers, out var fit, out var reason), "仿射拟合成功");
        check(fit is not null, $"拟合结果非空（原因：{reason}）");
        if (fit is null) return;

        check(Math.Abs(fit.MaxResidualPixelsObserved) < 1e-6, "无噪声样本残差为零");
        check(fit.SampleCount >= MapWorldFit.MinSamples, "参与拟合的样本数达标");

        var pixel = fit.ToPixel(120, -80);
        var expected = new Vec2((a * 120) + (b * -80) + c, (d * 120) + (e * -80) + f);
        check(Vec2.Distance(pixel, expected) < 0.01, "世界米换算成像素与真值一致");

        var world = fit.ToWorld(pixel.X, pixel.Y);
        check(world is not null, "像素能反算回世界米");
        if (world is { } back)
        {
            check(Math.Abs(back.X - 120) < 1e-6 && Math.Abs(back.Y + 80) < 1e-6, "往返换算无损");
        }

        // 少量噪声仍应拟合成功：真实点位保留 1 位小数，会有十分之几像素的抖动。
        var noisy = Samples(a, b, c, d, e, f, jitter: 0.4);
        check(MapWorldFit.TryFit(noisy, out var noisyFit, out _) && noisyFit is not null, "带亚像素噪声仍能拟合");
        check(noisyFit is null || noisyFit.MaxResidualPixelsObserved < 1.0, "噪声样本残差在 1 像素内");
    }

    private static void FitFailures(Action<bool, string> check)
    {
        check(!MapWorldFit.TryFit(null, out var none, out var noReason), "没有点位时拟合失败");
        check(none is null && noReason.Contains("样本不足"), $"空样本给中文原因：{noReason}");

        var few = Samples(1, 0, 0, 0, 1, 0, count: 5);
        check(!MapWorldFit.TryFit(few, out _, out var fewReason) && fewReason.Contains("样本不足"), "样本太少拟合失败");

        // 全部落在一条直线上：解不出二维换算，必须报退化而不是给个歪的。
        var line = new List<MapDisplayMarker>();
        for (var i = 0; i < 40; i++)
        {
            line.Add(new MapDisplayMarker(
                Id: i.ToString(), Category: 1, Sub: 1, Name: "线", X: i * 10, Y: i * 10, WorldX: i * 5, WorldZ: i * 5));
        }

        check(!MapWorldFit.TryFit(line, out _, out var lineReason), "共线样本拟合失败");
        check(lineReason.Contains("退化"), $"共线样本给中文原因：{lineReason}");

        // 点位与像素对不上（随机打散）：残差超标就该拒，不许拿歪的换算去画人。
        var scrambled = Samples(1, 0, 0, 0, 1, 0, jitter: 240);
        check(!MapWorldFit.TryFit(scrambled, out _, out var badReason), "残差过大拟合失败");
        check(badReason.Contains("残差"), $"残差过大给中文原因：{badReason}");
    }

    private static void Distances(Action<bool, string> check)
    {
        check(Math.Abs(MapTrack.DistanceMeters(0, 0, 3, 4) - 5) < 1e-9, "距离按 3-4-5 三角形算");
        check(MapTrack.DistanceMeters(7, 7, 7, 7) == 0, "同一个点距离为零");
        check(Math.Abs(MapTrack.DistanceMeters(-100, 50, 100, 50) - 200) < 1e-9, "东西向距离正确");
        check(Math.Abs(MapTrack.DefaultArriveRadiusMeters - 6.0) < 1e-9, "到达半径取 6 米这一档");
    }

    private static void EdgeAnchors(Action<bool, string> check)
    {
        // 全图缩到 1.0、视口居中在图心：图心就是视口中心。
        var view = new MapView(Zoom: 1.0, CenterX: 2048, CenterY: 2048);
        var inside = MapTrack.EdgeAnchor(view, ViewWidth, ViewHeight, 2048, 2048, 18);
        check(!inside.Clamped, "目标在视野内时不贴边");
        check(Math.Abs(inside.Point.X - (ViewWidth / 2.0)) < 0.01
            && Math.Abs(inside.Point.Y - (ViewHeight / 2.0)) < 0.01, "视野内的点就是屏幕点本身");

        var right = MapTrack.EdgeAnchor(view, ViewWidth, ViewHeight, 4048, 2048, 18);
        check(right.Clamped, "目标在右侧视野外时贴边");
        check(Math.Abs(right.Point.X - (ViewWidth - 18)) < 0.01, "右侧贴边点落在内缩边界上");
        check(Math.Abs(right.AngleDegrees) < 0.01, "向右的箭头角度为 0 度");

        var left = MapTrack.EdgeAnchor(view, ViewWidth, ViewHeight, 48, 2048, 18);
        check(left.Clamped && Math.Abs(left.Point.X - 18) < 0.01, "左侧贴边点落在内缩边界上");
        check(Math.Abs(Math.Abs(left.AngleDegrees) - 180) < 0.01, "向左的箭头角度为 180 度");

        var down = MapTrack.EdgeAnchor(view, ViewWidth, ViewHeight, 2048, 4048, 18);
        check(down.Clamped && Math.Abs(down.Point.Y - (ViewHeight - 18)) < 0.01, "下方贴边点落在内缩边界上");
        check(Math.Abs(down.AngleDegrees - 90) < 0.01, "向下的箭头角度为 90 度");

        var up = MapTrack.EdgeAnchor(view, ViewWidth, ViewHeight, 2048, 48, 18);
        check(up.Clamped && Math.Abs(up.Point.Y - 18) < 0.01, "上方贴边点落在内缩边界上");
        check(Math.Abs(up.AngleDegrees + 90) < 0.01, "向上的箭头角度为 -90 度");

        // 斜向出屏：贴边点仍在视口内，不能被推到画面外。
        var corner = MapTrack.EdgeAnchor(view, ViewWidth, ViewHeight, 4000, 4000, 18);
        check(corner.Clamped, "斜向出屏也贴边");
        check(corner.Point.X is >= 18 and <= ViewWidth - 18 && corner.Point.Y is >= 18 and <= ViewHeight - 18,
            "贴边点始终落在视口内");
    }

    private static void Pulses(Action<bool, string> check)
    {
        check(MapTrack.PulsePhase(0, 1600) == 0, "相位从 0 起");
        check(Math.Abs(MapTrack.PulsePhase(800, 1600) - 0.5) < 1e-9, "半周期相位为 0.5");
        check(MapTrack.PulsePhase(1600, 1600) == 0, "跨周期回绕到 0");
        check(MapTrack.PulsePhase(-400, 1600) is >= 0 and < 1, "负时间戳也不出 0..1");
        check(MapTrack.PulsePhase(123, 0) == 0, "周期为零时相位为 0");
        check(MapTrack.PulsePhase(400, 1600) < MapTrack.PulsePhase(1200, 1600), "相位随时间递增");
    }

    private static void Routes(Action<bool, string> check)
    {
        var stops = new[]
        {
            new MapRouteStop("a", "甲", 0, 0),
            new MapRouteStop("b", "乙", 100, 0),
            new MapRouteStop("c", "丙", 200, 0),
        };

        var tracker = new MapRouteTracker(stops);
        check(tracker.Total == 3 && !tracker.Finished, "路线装进三站");
        check(tracker.Current?.MarkerId == "a", "一开始指着第一站");

        var first = tracker.Update(0, 0);
        check(first.Arrived, "站在第一站上算到达");
        check(first.Index == 1 && first.Stop?.MarkerId == "b", "到达后自动推进到第二站");
        check(Math.Abs(first.DistanceMeters - 100) < 1e-9, "到第二站的距离是 100 米");
        check(Math.Abs(first.RemainingMeters - 200) < 1e-9, "剩余总路程是 200 米");

        var second = tracker.Update(95, 0);
        check(second.Arrived, "进 6 米算到达");
        check(second.Index == 2 && second.Stop?.MarkerId == "c", "一次只推一站");
        check(Math.Abs(second.DistanceMeters - 105) < 1e-9, "到第三站的距离是 105 米");
        check(Math.Abs(second.RemainingMeters - 105) < 1e-9, "剩余总路程同步收敛");

        var last = tracker.Update(200, 0);
        check(last.Finished && tracker.Finished, "走完最后一站");
        check(last.Stop is null && last.RemainingMeters == 0, "走完后没有当前站、剩余为零");
        check(tracker.Current is null, "走完后当前站为空");

        // 两站挤在半径里：应该一次连推两站，而不是卡在原地打转。
        var packed = new MapRouteTracker(new[]
        {
            new MapRouteStop("a", "甲", 0, 0),
            new MapRouteStop("b", "乙", 3, 0),
            new MapRouteStop("c", "丙", 100, 0),
        });
        var jumped = packed.Update(0, 0);
        check(jumped.Index == 2 && jumped.Stop?.MarkerId == "c", "两站都在半径内时一次跳到再下一站");

        var empty = new MapRouteTracker(Array.Empty<MapRouteStop>());
        check(empty.Finished && empty.Total == 0, "没有站点时立即算走完");
        check(empty.Update(1, 1).Finished, "空路线喂位置也不会炸");

        var zeroRadius = new MapRouteTracker(stops, 0);
        check(Math.Abs(zeroRadius.ArriveRadiusMeters - MapTrack.DefaultArriveRadiusMeters) < 1e-9, "半径传 0 时回落到默认值");
    }
}
