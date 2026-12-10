using XingYuan.Core;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Localization;
using XingYuan.Core.Navigation;
using XingYuan.Core.Vision;

/// <summary>第 34 组（1-8 小地图定位器）：标定契约、坐标底座、健康闸、定位精度与全部具名失败原因。</summary>
internal static class LocatorAssertions
{
    private static readonly string Tmp = Path.Combine(AppContext.BaseDirectory, "tmp-locator");

    internal static void Run(Action<bool, string> check)
    {
        Calibration(check);
        CoordinateBase(check);
        Basemap(check);
        Health(check);
        Locating(check);
        Directory.Delete(Tmp, true);
    }

    private static void Calibration(Action<bool, string> check)
    {
        var basemap = LocatorFixtures.Basemap();
        var calib = LocatorFixtures.Calibration(basemap);

        check(calib.Validate().Ok, "定位器: 标定自洽，Validate 通过");
        check(Math.Abs(calib.Validate().MaxResidualMeters) < 1e-9, "定位器: 自洽标定的最大残差为 0");

        var parsed = LocatorCalibration.Parse(LocatorFixtures.Json(calib));
        check(parsed.Validate().Ok, "定位器: 标定 JSON 解析后仍可校核通过");
        check(parsed.MinimapRect.Equals(calib.MinimapRect)
              && parsed.BasemapSha256 == calib.BasemapSha256
              && Math.Abs(parsed.RotationDegrees - calib.RotationDegrees) < 1e-9
              && parsed.Anchors.Count == calib.Anchors.Count,
            "定位器: 标定 JSON 往返保留圆盘矩形/sha/旋转/锚点数");

        check((calib with { Schema = 2 }).Validate().Reason == "calibration-drift:schema=2",
            "定位器: schema 不符 -> calibration-drift:schema=2");
        check((calib with { MinimapRect = new RectI(0, 0, 16, 16) }).Validate().Reason == "calibration-degenerate:transform",
            "定位器: 圆盘矩形过小 -> calibration-degenerate:transform");
        check((calib with { Anchors = Array.Empty<CalibrationAnchor>() }).Validate().Reason == "calibration-missing:anchors",
            "定位器: 无锚点 -> calibration-missing:anchors");
        check((calib with
        {
            Anchors = new[]
            {
                new CalibrationAnchor(10, 10, 0, 0),
                new CalibrationAnchor(20, 20, 0, 0),
                new CalibrationAnchor(30, 30, 0, 0),
            },
        }).Validate().Reason == "calibration-degenerate:anchors-collinear",
            "定位器: 共线锚点 -> calibration-degenerate:anchors-collinear");

        var drifted = calib with
        {
            Anchors = new[]
            {
                calib.Anchors[0] with { WorldX = calib.Anchors[0].WorldX + 3 },
                calib.Anchors[1],
                calib.Anchors[2],
            },
        };
        var driftedCheck = drifted.Validate();
        check(!driftedCheck.Ok
              && driftedCheck.Reason.StartsWith("calibration-residual-too-high:", StringComparison.Ordinal)
              && Math.Abs(driftedCheck.MaxResidualMeters - 3) < 1e-6,
            "定位器: 锚点偏 3m -> calibration-residual-too-high:3.00");

        check(LocatorReasons.Base("calibration-drift:basemap-sha256") == "calibration-drift",
            "定位器: 失败原因可归一成基名（台账按基名统计）");

        Directory.CreateDirectory(Tmp);
        LocatorCalibration.TryLoad(Path.Combine(Tmp, "absent.json"), out _, out var missingReason);
        check(missingReason == "calibration-missing:file", "定位器: 标定文件缺失 -> calibration-missing:file");

        var path = Path.Combine(Tmp, "synthetic.json");
        File.WriteAllText(path, LocatorFixtures.Json(calib));
        var loaded = LocatorCalibration.TryLoad(path, out var loadedCalibration, out _);
        check(loaded && loadedCalibration is { MapId: "synthetic" } && loadedCalibration.Validate().Ok,
            "定位器: 标定文件可加载并校核");

        var broken = Path.Combine(Tmp, "broken.json");
        File.WriteAllText(broken, "{ not json");
        LocatorCalibration.TryLoad(broken, out _, out var brokenReason);
        check(brokenReason == "calibration-missing:parse", "定位器: 坏 JSON -> calibration-missing:parse");
    }

    private static void CoordinateBase(Action<bool, string> check)
    {
        var basemap = LocatorFixtures.Basemap();
        var calib = LocatorFixtures.Calibration(basemap);

        var pixel = new Vec2(311.25, 402.5);
        var world = calib.BasemapPixelToWorld(pixel.X, pixel.Y);
        check(Vec2.Distance(calib.WorldToBasemapPixel(world.X, world.Y), pixel) < 1e-9,
            "定位器: 底图像素->世界->像素 往返误差 < 1e-9");

        var worldIn = new Vec2(1400.25, -622.5);
        var back = calib.WorldToBasemapPixel(worldIn.X, worldIn.Y);
        check(Vec2.Distance(calib.BasemapPixelToWorld(back.X, back.Y), worldIn) < 1e-9,
            "定位器: 世界->底图像素->世界 往返误差 < 1e-9");

        check(Math.Abs(calib.DiscDiameterMeters - 118.0) < 1e-9, "定位器: 圆盘覆盖 118 米（236px x 0.5m）");
        check(Math.Abs(calib.DiscDiameterBasemapPx - 236.0) < 1e-9, "定位器: 圆盘在底图上占 236 像素（118m x 2px/m）");
        check(Math.Abs(Vec2.Distance(calib.BasemapPixelToWorld(256, 256), calib.BasemapPixelToWorld(257, 256)) - 0.5) < 1e-9,
            "定位器: 1 底图像素 = 1/pxPerM 米");

        var rotated = calib with { RotationDegrees = 90 };
        var shifted = rotated.BasemapPixelToWorld(266, 256);
        check(Math.Abs(shifted.X - rotated.OriginX) < 1e-9 && Math.Abs(shifted.Y - (rotated.OriginZ + 5)) < 1e-9,
            "定位器: rotation 90 度把底图 +u 映射到世界 +Z");

        check(Math.Abs(Vec2.Distance(calib.BasemapPixelToWorld(256, 256), new Vec2(LocatorFixtures.OriginX, LocatorFixtures.OriginZ))) < 1e-9,
            "定位器: 底图中心就是标定原点");
    }

    private static void Basemap(Action<bool, string> check)
    {
        Directory.CreateDirectory(Tmp);
        var basemap = LocatorFixtures.Basemap();
        var calib = LocatorFixtures.Calibration(basemap);

        MinimapLocator.TryCreate(null, calib, null, out _, out var noBasemap);
        check(noBasemap == "calibration-missing:basemap", "定位器: 没有底图 -> calibration-missing:basemap");
        MinimapLocator.TryCreate(basemap, null, null, out _, out var noCalibration);
        check(noCalibration == "calibration-missing:calibration", "定位器: 没有标定 -> calibration-missing:calibration");

        var built = MinimapLocator.TryCreate(basemap, calib, null, out var locator, out var reason);
        check(built && locator is not null && reason.Length == 0, "定位器: 装配成功且原因串为空");

        var wrongSize = new MinimapBasemap(64, 64, LocatorFixtures.PxPerM, new byte[64 * 64], string.Empty);
        MinimapLocator.TryCreate(wrongSize, calib, null, out _, out var sizeReason);
        check(sizeReason == "calibration-degenerate:basemap-size", "定位器: 底图尺寸与标定不符 -> calibration-degenerate:basemap-size");

        MinimapBasemap.TryLoad(Path.Combine(Tmp, "absent.gray"), calib, out _, out var missingBasemap);
        check(missingBasemap == "calibration-missing:basemap", "定位器: 底图文件缺失 -> calibration-missing:basemap");

        var grayPath = Path.Combine(Tmp, "synthetic.gray");
        File.WriteAllBytes(grayPath, basemap.Gray.ToArray());
        var loadedOk = MinimapBasemap.TryLoad(grayPath, calib, out var loaded, out _);
        check(loadedOk && loaded is not null && loaded.Sha256 == calib.BasemapSha256, "定位器: 底图文件加载并核对 sha256");

        File.WriteAllBytes(grayPath, new byte[3]);
        MinimapBasemap.TryLoad(grayPath, calib, out _, out var shortReason);
        check(shortReason == "calibration-degenerate:basemap-size", "定位器: 底图字节数不符 -> calibration-degenerate:basemap-size");

        File.WriteAllBytes(grayPath, basemap.Gray.ToArray());
        MinimapBasemap.TryLoad(grayPath, calib with { BasemapSha256 = "deadbeef" }, out _, out var driftReason);
        check(driftReason == "calibration-drift:basemap-sha256", "定位器: 底图 sha 不符 -> calibration-drift:basemap-sha256");
    }

    private static void Health(Action<bool, string> check)
    {
        var basemap = LocatorFixtures.Basemap();
        var calib = LocatorFixtures.Calibration(basemap);
        var good = LocatorFixtures.FrameAt(basemap, calib, LocatorFixtures.OriginX, LocatorFixtures.OriginZ, 1);

        var goodVerdict = MinimapHealth.Check(good, calib.MinimapRect);
        check(goodVerdict.Ok && goodVerdict.FlatRatio < MinimapHealth.MaxFlatRatio && goodVerdict.Std >= MinimapHealth.MinStd,
            "定位器: 正常帧健康检查通过");
        check(MinimapHealth.Check(LocatorFixtures.Uniform(6, 2), calib.MinimapRect).Reason == "minimap-too-dark",
            "定位器: 过暗 -> minimap-too-dark");
        check(MinimapHealth.Check(LocatorFixtures.Uniform(120, 3), calib.MinimapRect).Reason == "minimap-occluded:flat",
            "定位器: 纯色 -> minimap-occluded:flat");
        check(MinimapHealth.Check(LocatorFixtures.Panel(4), calib.MinimapRect).Reason == "minimap-occluded:panel",
            "定位器: 面板遮挡 -> minimap-occluded:panel");
        check(MinimapHealth.Check(good, new RectI(2000, 1100, 236, 236)).Reason == "roi-out-of-frame",
            "定位器: ROI 完全在画面外 -> roi-out-of-frame");
    }

    private static void Locating(Action<bool, string> check)
    {
        var basemap = LocatorFixtures.Basemap();
        var calib = LocatorFixtures.Calibration(basemap);
        if (!MinimapLocator.TryCreate(basemap, calib, null, out var locator, out var reason) || locator is null)
        {
            check(false, $"定位器: 装配失败（{reason}）");
            return;
        }

        double Error(LocatorResult result, Vec2 expected)
            => result.Ok ? Vec2.Distance(new Vec2(result.Position.WorldX, result.Position.WorldZ), expected) : double.PositiveInfinity;

        var a = calib.BasemapPixelToWorld(200, 200);
        var frameA = LocatorFixtures.FrameAt(basemap, calib, a.X, a.Y, 10);
        var ticks = Clock.NowTicks();
        var resultA = locator.Locate(frameA, SceneId.World, ticks);
        check(Error(resultA, a) <= 1.5, $"定位器: 世界点 A 定位误差 {Error(resultA, a):F2}m <= 1.5m");

        var b = calib.BasemapPixelToWorld(352, 200);
        var resultB = locator.Locate(LocatorFixtures.FrameAt(basemap, calib, b.X, b.Y, 11), SceneId.World, ticks + Clock.MsToTicks(100));
        check(Error(resultB, b) <= 1.5, $"定位器: 局部记忆窗口内跳远仍回全局，误差 {Error(resultB, b):F2}m <= 1.5m（{resultB.Reason}）");

        MinimapLocator.TryCreate(basemap, calib, null, out var cold, out _);
        var coldB = cold!.Locate(LocatorFixtures.FrameAt(basemap, calib, b.X, b.Y, 26), SceneId.World, ticks);
        check(Error(coldB, b) <= 1.5, $"定位器: 无记忆冷启动一次定位到远处世界点，误差 {Error(coldB, b):F2}m（{coldB.Reason}）");

        var c = calib.BasemapPixelToWorld(256, 352);
        var resultC = locator.Locate(LocatorFixtures.FrameAt(basemap, calib, c.X, c.Y, 12), SceneId.World, ticks + Clock.MsToTicks(200));
        check(Error(resultC, c) <= 1.5, $"定位器: 世界点 C 定位误差 {Error(resultC, c):F2}m <= 1.5m");

        check(resultA.Score >= LocatorOptions.Default.MinScore && resultA.Candidates > 0,
            $"定位器: 峰值分数 {resultA.Score:F2} >= {LocatorOptions.Default.MinScore:F2} 且候选数 {resultA.Candidates} > 0");
        check(resultA.Position.Confidence >= 0.6, $"定位器: 置信度 {resultA.Position.Confidence:F2} >= 0.60");

        var noisy = LocatorFixtures.FrameAt(basemap, calib, a.X, a.Y, 13, noise: 6);
        check(Error(locator.Locate(noisy, SceneId.World, ticks + Clock.MsToTicks(300)), a) <= 2.5,
            "定位器: ROI 加 ±6 噪声后仍定位成功且误差 <= 2.5m");

        var attemptsBefore = locator.Stats.Attempts;
        var again = locator.Locate(frameA, SceneId.World, ticks);
        check(again.Position.Equals(resultA.Position) && locator.Stats.Attempts == attemptsBefore + 1,
            "定位器: 同一帧重复定位结果一致且只计一次尝试");

        locator.Locate(LocatorFixtures.FrameAt(basemap, calib, a.X, a.Y, 14, noise: 3), SceneId.World, ticks + Clock.MsToTicks(400));
        var near = calib.BasemapPixelToWorld(216, 208);
        var nearResult = locator.Locate(LocatorFixtures.FrameAt(basemap, calib, near.X, near.Y, 15), SceneId.World, ticks + Clock.MsToTicks(500));
        check(Error(nearResult, near) <= 1.5, "定位器: 记忆窗口内的近距离移动走局部搜索且结果正确");

        locator.Reset();
        var afterReset = locator.Locate(frameA, SceneId.World, ticks + Clock.MsToTicks(600));
        check(afterReset.Position.Equals(resultA.Position), "定位器: Reset 后回全局搜索，结果与首次一致");

        check(locator.Locate(frameA, SceneId.Map, ticks + Clock.MsToTicks(700)).Reason == "minimap-not-in-scene",
            "定位器: 不在世界场景 -> minimap-not-in-scene");

        var outOfFrame = calib with { MinimapRect = new RectI(1800, 900, 236, 236) };
        MinimapLocator.TryCreate(basemap, outOfFrame, null, out var outside, out _);
        check(outside is not null && outside.Locate(frameA, SceneId.World, ticks).Reason == "roi-out-of-frame",
            "定位器: 圆盘矩形越界 -> roi-out-of-frame");

        MinimapLocator.TryCreate(basemap, calib, null, out var strict, out _, new LocatorOptions { MinScore = 1.01 });
        var strictResult = strict!.Locate(frameA, SceneId.World, ticks);
        check(strictResult.Reason.StartsWith("locator-low-confidence:", StringComparison.Ordinal),
            "定位器: 置信门槛不可达 -> locator-low-confidence:<分数>");
        check(strict.Stats.LastReason == "locator-low-confidence", "定位器: 台账记录最近失败原因的基名");

        var ambiguousBasemap = LocatorFixtures.AmbiguousBasemap();
        var ambiguousCalibration = LocatorFixtures.Calibration(ambiguousBasemap);
        var ambiguousAt = ambiguousCalibration.BasemapPixelToWorld(134, 254);
        MinimapLocator.TryCreate(ambiguousBasemap, ambiguousCalibration, null, out var ambiguous, out _);
        var ambiguousResult = ambiguous!.Locate(
            LocatorFixtures.FrameAt(ambiguousBasemap, ambiguousCalibration, ambiguousAt.X, ambiguousAt.Y, 16),
            SceneId.World,
            ticks);
        check(ambiguousResult.Reason.StartsWith("locator-ambiguous-peak:", StringComparison.Ordinal),
            $"定位器: 两处等强峰 -> locator-ambiguous-peak:<峰次比>（{ambiguousResult.Reason}）");

        var fresh = new[] { 21, 22, 23 }.Select(sequence => LocatorFixtures.FrameAt(basemap, calib, a.X, a.Y, sequence)).ToArray();
        MinimapLocator.TryCreate(basemap, calib, null, out var ledger, out _);
        foreach (var frame in fresh) ledger!.Locate(frame, SceneId.World, ticks);
        ledger!.Locate(LocatorFixtures.Uniform(6, 24), SceneId.World, ticks);
        check(ledger.Stats.Attempts == ledger.Stats.Succeeded + ledger.Stats.Failed && ledger.Stats.Failed == 1,
            $"定位器: 台账 Attempts={ledger.Stats.Attempts} = Succeeded {ledger.Stats.Succeeded} + Failed {ledger.Stats.Failed}（last={ledger.Stats.LastReason}）");

        check(Math.Abs(MinimapLocator.ScreenAngleToFacing(0) - 270) < 1e-9, "定位器: 屏幕 0 度（向上）= 世界 270 度");
        check(Math.Abs(MinimapLocator.ScreenAngleToFacing(90) - 0) < 1e-9, "定位器: 屏幕 90 度（向右）= 世界 0 度");
        check(Math.Abs(MinimapLocator.ScreenAngleToFacing(180) - 90) < 1e-9, "定位器: 屏幕 180 度（向下）= 世界 90 度");
        check(Math.Abs(MinimapLocator.ScreenAngleToFacing(270) - 180) < 1e-9, "定位器: 屏幕 270 度（向左）= 世界 180 度");
        check(Math.Abs(MinimapLocator.ScreenAngleToFacing(0)
                       - ((PurePursuit.HeadingOf(new Vec2(0, -1)) % 360 + 360) % 360)) < 1e-9,
            "定位器: 朝向约定与 PurePursuit.HeadingOf 一致");

        var arrow = LocatorFixtures.ArrowOf(frameA);
        MinimapLocator.TryCreate(basemap, calib, arrow, out var facingLocator, out _);
        check(Math.Abs(facingLocator!.EstimateFacingDegrees(frameA) - 270) < 1e-6,
            "定位器: 箭头模板取自本帧时最佳转角为 0（世界朝上 270 度）");

        var repeat = locator.Locate(LocatorFixtures.FrameAt(basemap, calib, a.X, a.Y, 25), SceneId.World, ticks + Clock.MsToTicks(800));
        // 只比坐标：PositionSnapshot 里还有每帧的时间戳，整struct 相等会把「可复现」误判成失败。
        check(Error(repeat, a) <= 1.5
              && Math.Abs(repeat.Position.WorldX - resultA.Position.WorldX) < 1e-9
              && Math.Abs(repeat.Position.WorldZ - resultA.Position.WorldZ) < 1e-9,
            "定位器: 同世界点重新渲染的帧给出同一结果（离线可复现）");
    }
}