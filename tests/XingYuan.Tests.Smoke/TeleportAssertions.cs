using System.Globalization;
using XingYuan.Core;
using XingYuan.Core.Input;
using XingYuan.Core.Maps;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

/// <summary>第 35 组（1-7 传送全流程）：模板集契约、区域滑窗、地图视图判据、视口自标定、阶段状态机与 §5.5 全部具名失败原因。</summary>
internal static class TeleportAssertions
{
    internal static void Run(Action<bool, string> check)
    {
        Templates(check);
        Scanning(check);
        MapViews(check);
        Calibration(check);
        Policy(check);
        Flow(check);
        if (Directory.Exists(TeleportFixtures.Root)) Directory.Delete(TeleportFixtures.Root, true);
    }

    private static void Templates(Action<bool, string> check)
    {
        var path = FindRepoFile("data/scenes/teleport.json") ?? string.Empty;
        var loaded = TeleportTemplateSet.TryLoad(path, out var real, out var loadReason);
        check(loaded && real is { Synthetic: true } && real.Count == 6 && real.Blacklist.Count == 1,
            $"传送: teleport.json 可加载、合成来源、模板 {real?.Count} 条、黑名单 {real?.Blacklist.Count} 条（{loadReason}）");
        if (real is null) return;
        check(real.IsClickable("tp.tp_001"), "传送: 已解锁图标可点（tp.tp_001 -> true）");
        check(!real.IsClickable("tp.tp_005_locked"), "传送: 未解锁图标永不点（tp.tp_005_locked -> false）");
        check(!real.IsClickable("guard.map_close"), "传送: 黑名单图标永不点（guard.map_close -> false）");
        TeleportTemplateSet.TryLoad(Path.Combine(TeleportFixtures.Root, "absent.json"), out _, out var missing);
        check(missing == "teleport-templates-missing", $"传送: 模板文件缺失 -> {missing}");
        var unreadable = TeleportFixtures.Load("broken.json", "{ \"version\": 1, 这不是 JSON");
        check(unreadable == "teleport-templates-unreadable", $"传送: 坏 JSON -> {unreadable}（期望 teleport-templates-unreadable）");
        var typo = TeleportFixtures.Load("typo.json", TeleportFixtures.TemplateJson(TeleportFixtures.TemplateEntry("tp.tp_001", 5), "\"guard.typo\""));
        check(typo == "teleport-templates-invalid", $"传送: 黑名单指向不存在的模板 -> {typo}");
        var nobody = TeleportFixtures.Load("nobody.json", TeleportFixtures.TemplateJson(TeleportFixtures.TemplateEntry("guard.x", 6)));
        check(nobody == "teleport-templates-invalid", $"传送: 没有一个可点模板 -> {nobody}");
    }

    private static void Scanning(Action<bool, string> check)
    {
        var body = TeleportFixtures.MapBody();
        var templates = TeleportFixtures.Templates(body.Buffer, TeleportFixtures.Icons());
        var hits = templates.Scan(body.Buffer, TeleportFixtures.BodyRect, TeleportFixtures.ScanStepX, TeleportFixtures.ScanStepY, 0.95, 400, out var raw);
        check(hits.Count == 3 && raw == 3, $"传送: 合法步长 24×22 只命中放置的 3 个图标（kept={hits.Count} raw={raw}）");
        check(hits.Count > 0 && hits.All(h => h.Score >= 0.95), $"传送: 命中分数最低 {Lowest(hits):F2} >= 0.95");
        var small = Catch(() => templates.Scan(body.Buffer, TeleportFixtures.BodyRect, 8, 22, 0.95, 400, out _));
        check(small == "scan-grid-invalid", $"传送: 步长 8（短边 44 的一半是 22）-> {small}");
        var large = Catch(() => templates.Scan(body.Buffer, TeleportFixtures.BodyRect, 24, 60, 0.95, 400, out _));
        check(large == "scan-grid-invalid", $"传送: 步长 60（大于短边 44）-> {large}");
        var timeout = Catch(() => templates.Scan(body.Buffer, new RectI(0, 0, TeleportFixtures.Width, TeleportFixtures.Height), 22, 22, 0.95, -1, out _));
        check(timeout == "scan-timeout", $"传送: budgetMs=-1 扫全屏 86×48 窗 -> {timeout}");
        var iou = TeleportTemplateSet.Iou(new RectI(0, 0, 48, 44), new RectI(20, 0, 48, 44));
        check(Math.Abs(iou - 1232.0 / 2992.0) < 1e-9, $"传送: 两窗 IoU = {iou:F3}（交集 1232 / 并集 2992）");
        check(Math.Abs(TeleportTemplateSet.DedupIou - 0.30) < 1e-9, $"传送: 去重阈值 {TeleportTemplateSet.DedupIou:F2} = 0.30");
        var window = TeleportFixtures.IconWindows[0];
        var oneIdentity = TeleportFixtures.Templates(body.Buffer, (TeleportFixtures.IconIds[0], window));
        var merged = oneIdentity.Scan(body.Buffer, new RectI(window.X, window.Y, window.Width + TeleportFixtures.ScanStepX, window.Height),
            TeleportFixtures.ScanStepX, TeleportFixtures.ScanStepY, -2, 400, out var mergedRaw);
        check(mergedRaw == 2 && merged.Count == 1 && merged[0].Score >= 0.99,
            $"传送: 同一图标被两个重叠窗口命中 -> raw={mergedRaw} kept={merged.Count} 最高 {Best(merged):F2}");
        var conflicting = TeleportFixtures.Templates(body.Buffer, (TeleportFixtures.IconIds[0], window), ("tp.conflict", window));
        check(conflicting.Scan(body.Buffer, window, TeleportFixtures.ScanStepX, TeleportFixtures.ScanStepY, 0.95, 400, out _).Count == 0,
            "传送: 同一图标与两个不同节点模板同分时拒绝身份猜测");
    }

    private static void MapViews(Action<bool, string> check)
    {
        var body = TeleportFixtures.MapBody();
        var commission = TeleportFixtures.Commission();
        var panel = TeleportFixtures.MapPanel();
        TeleportMapView.TryCreate(null, out _, out var noAnchors);
        check(noAnchors == "teleport-anchors-missing:map.title", $"传送: 没有锚点集 -> {noAnchors}");
        TeleportMapView.TryCreate(TeleportFixtures.Anchors(body, commission, panel, TeleportMapView.ConfirmButtonAnchor), out _, out var noButton);
        check(noButton == "teleport-anchors-missing:tp.confirm_button", $"传送: 缺 tp.confirm_button -> {noButton}");
        var built = TeleportMapView.TryCreate(TeleportFixtures.Anchors(body, commission, panel), out var view, out _);
        check(built && view is not null && view.ScanRegion.Equals(TeleportFixtures.BodyRect),
            $"传送: 锚点齐备即建成视图（扫区 {view?.ScanRegion.Width}×{view?.ScanRegion.Height}）");
        if (view is null) return;
        check(view.Classify(body.Buffer) == MapViewKind.MapBody, "传送: 贴冒险地图图标 -> MapBody");
        check(view.Classify(commission.Buffer) == MapViewKind.Commission, "传送: 贴委托图标 -> Commission");
        check(view.Classify(TeleportFixtures.World().Buffer) == MapViewKind.Unknown, "传送: 空帧 -> Unknown");
        var gap = view.TitleScore(body.Buffer) - view.CommissionScore(body.Buffer);
        check(gap >= 0.15, $"传送: 地图本体与委托视图的分数差 {gap:F2} >= 0.15");
        check(!view.HasConfirmPanel(body.Buffer) && view.HasConfirmPanel(panel.Buffer),
            $"传送: 确认面板判据只在面板帧上成立（本体 {view.ConfirmPanelScore(body.Buffer):F2} / 面板 {view.ConfirmPanelScore(panel.Buffer):F2}）");
        var button = view.ConfirmButtonPoint(panel.Buffer.Meta);
        check(Math.Abs(button.X - 820) < 1e-9 && Math.Abs(button.Y - 550) < 1e-9, $"传送: 确认按钮中心 = {button.X:F0},{button.Y:F0}（参考系 820,550）");
    }

    private static void Calibration(Action<bool, string> check)
    {
        var fit = new ViewTransform(0.5, 20, 640, 360);
        var world = new[] { new Vec2(0, 0), new Vec2(400, 0), new Vec2(0, 300), new Vec2(400, 300) };
        var pixels = world.Select(fit.ToPixel).ToArray();
        var report = TeleportCalibration.Fit(pixels, world);
        check(report.Ok && report.ResidualMeters < 0.01 && report.Icons == 4,
            $"传送: 4 点配准成功，残差 {report.ResidualMeters:F2}m、参与图标 {report.Icons} 个");
        check(Math.Abs(report.Transform.Scale - 0.5) < 1e-6 && Math.Abs(report.Transform.RotationDegrees - 20) < 1e-6,
            $"传送: 反解 scale={report.Transform.Scale:F2}px/m、rotation={report.Transform.RotationDegrees:F1}°");
        var probe = new Vec2(123.5, -456.25);
        var roundTrip = report.Transform.ToWorld(report.Transform.ToPixel(probe));
        check(Vec2.Distance(roundTrip, probe) < 1e-9, $"传送: ToPixel/ToWorld 往返误差 {Vec2.Distance(roundTrip, probe):E1}m");
        var one = TeleportCalibration.Fit(new[] { pixels[0] }, new[] { world[0] });
        check(one.Reason == "calibration-insufficient-anchors", $"传送: 只有 1 个图标 -> {one.Reason}（icons={one.Icons}）");
        var collinearWorld = new[] { new Vec2(0, 0), new Vec2(100, 100), new Vec2(200, 200) };
        var collinear = TeleportCalibration.Fit(collinearWorld.Select(fit.ToPixel).ToArray(), collinearWorld);
        check(collinear.Reason == "calibration-degenerate", $"传送: 三点共线 -> {collinear.Reason}（{collinear.Detail}）");
        var skewed = pixels.ToArray();
        skewed[1] = new Vec2(skewed[1].X + 200, skewed[1].Y);
        var high = TeleportCalibration.Fit(skewed, world);
        check(!high.Ok && high.Reason == "calibration-residual-too-high",
            $"传送: 一个点偏 200px -> {high.Reason}（残差 {high.ResidualMeters:F1}m > {high.MaxResidualMeters:F0}m）");
        var flipped = new ViewTransform(0.5, 200, 1600, 900);
        var locked = TeleportCalibration.Fit(world.Select(flipped.ToPixel).ToArray(), world, fit);
        check(locked.Reason == "calibration-residual-too-high" && locked.Detail.StartsWith("prior-locked", StringComparison.Ordinal),
            $"传送: prior 锁定拒绝 180° 错误解 -> {locked.Reason}（{locked.Detail}）");
    }

    private static void Policy(Action<bool, string> check)
    {
        var clamped = new TeleportOptions { MaxPans = 99, PanStepPx = 10, ScanStepX = 1, ArrivalToleranceM = 999, ScanMinScore = 0.1 }.Clamp(out var notes);
        var text = string.Join(" | ", notes);
        check(clamped.MaxPans == 8 && clamped.PanStepPx == 300 && clamped.ScanStepX == 16 && Math.Abs(clamped.ArrivalToleranceM - 50) < 1e-9
              && Math.Abs(clamped.ScanMinScore - 0.6) < 1e-9 && text.Contains("maxPans=99→8", StringComparison.Ordinal)
              && text.Contains("panStepPx=10→300", StringComparison.Ordinal) && text.Contains("scanStepX=1→16", StringComparison.Ordinal)
              && text.Contains("arrivalToleranceM=999→50", StringComparison.Ordinal) && text.Contains("scanMinScore=0.1→0.6", StringComparison.Ordinal),
            $"传送: 越界参数全被钳制且条条留痕（{text}）");
        check(TeleportLimits.MaxConfirms == 1, $"传送: 确认点击上限恒为 {TeleportLimits.MaxConfirms}（不可配置调大）");
        var mapped = string.Join(",", new[] { "tp.tp_007_locked", "tp.tp_007", "guard.x" }.Select(id => TeleportJob.NodeIdOf(id) ?? "null"));
        check(mapped == "tp_007,tp_007,null", $"传送: 模板 id -> 节点 id = {mapped}");
        check(TeleportReasons.ScanGridInvalid == TeleportScanLimits.ScanGridInvalid && TeleportReasons.ScanTimeout == TeleportScanLimits.ScanTimeout
              && TeleportReasons.TemplatesMissing == TeleportReasonsOf.TemplatesMissing,
            "传送: 失败原因字面量只有一处定义（scan-grid-invalid / scan-timeout / teleport-templates-missing）");
        check(TeleportReasons.Base("arrival-mismatch:12.3") == "arrival-mismatch" && TeleportReasons.Detail("node-invalid:tp_9") == "tp_9",
            $"传送: 原因串切分 = {TeleportReasons.Base("arrival-mismatch:12.3")}/{TeleportReasons.Detail("node-invalid:tp_9")}");
        var types = typeof(TeleportJob).Assembly.GetTypes();
        check(!types.Any(t => t.Name.Contains("Thread", StringComparison.Ordinal)), $"传送: Core 的 {types.Length} 个类型里没有 Thread 轮询类型");
        var statics = typeof(TeleportJob).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        check(statics.All(f => f.IsLiteral || f.IsInitOnly) && ReferenceEquals(TeleportOptions.Default, TeleportOptions.Default),
            $"传送: TeleportJob 无公共静态可变状态（{statics.Length} 个静态字段都是 const）、TeleportOptions.Default 是只读单例");
    }

    private static void Flow(Action<bool, string> check)
    {
        var body = TeleportFixtures.MapBody();
        var targetBody = TeleportFixtures.MapBody(withTargets: true);
        var shifted = TeleportFixtures.MapBody(-TeleportFixtures.ScanStepY, withTargets: true);
        var panel = TeleportFixtures.MapPanel();
        var commission = TeleportFixtures.Commission();
        var world = TeleportFixtures.World();
        var icons = TeleportFixtures.Icons().Concat(new[]
        {
            ("tp.tp_007", TeleportFixtures.TargetWindow), ("tp.tp_008", TeleportFixtures.PanTargetWindow),
        }).ToArray();
        var templates = TeleportFixtures.Templates(targetBody.Buffer, icons);
        TeleportMapView.TryCreate(TeleportFixtures.Anchors(body, commission, panel), out var view, out var viewReason);
        if (view is null)
        {
            check(false, $"传送: 地图视图建不起来（{viewReason}）");
            return;
        }

        var nodes = TeleportFixtures.NodeSource();
        var target = TeleportFixtures.WorldOf(TeleportFixtures.TargetPixel);
        var success = TeleportFixtures.Surface(target).Add(targetBody, SceneId.Map).Add(targetBody, SceneId.Map).Add(targetBody, SceneId.Map)
            .Add(panel, SceneId.Map).Add(world, SceneId.World);
        var job = Job(view, templates, nodes, "tp_007", success);
        var report = job.Run();
        check(report.Ok && report.Stage == TeleportStage.Done, $"传送: 全流程成功 -> Ok={report.Ok} reason={report.Reason} stage={report.StageName}");
        check(report.Confirms == 1, $"传送: 确认点击恰好 {report.Confirms} 次");
        check(report.Scans >= 1 && report.Icons >= 3, $"传送: 扫描 {report.Scans} 次、参与配准 {report.Icons} 个图标");
        check(report.ResidualMeters < 3, $"传送: 配准残差 {report.ResidualMeters:F2}m < 3m");
        var steps = report.Steps;
        check(new[] { TeleportJob.StepScan, TeleportJob.StepCalibrate, TeleportJob.StepSelect, TeleportJob.StepConfirm, TeleportJob.StepArrive }
            .All(s => IndexOf(steps, s) >= 0), $"传送: 台账含 scan/calibrate/select/confirm/arrive（共 {steps.Count} 条）");
        check(IndexOf(steps, TeleportJob.StepSelect) >= 0 && IndexOf(steps, TeleportJob.StepSelect) < IndexOf(steps, TeleportJob.StepConfirm),
            $"传送: 确认 #{IndexOf(steps, TeleportJob.StepConfirm)} 在选中 #{IndexOf(steps, TeleportJob.StepSelect)} 之后（闸门全在点击之前）");
        check(report.ArrivalVerified && report.ArrivalMeters < 1, $"传送: 落点坐标级校验通过（{report.ArrivalMeters:F2}m）");
        check(report.StageName == "done" && report.StageName.All(c => c == '-' || char.IsAsciiLetterLower(c)),
            $"传送: 台账 stageName={report.StageName}（连字符小写，取自 TeleportStageName.Of）");
        check(report.Pans == job.Pans && report.Scans == job.Scans && report.Confirms == job.Confirms && report.Icons == job.Icons
              && Math.Abs(report.ResidualMeters - job.ResidualMeters) < 1e-9 && Math.Abs(report.ArrivalMeters - job.ArrivalMeters) < 1e-9,
            $"传送: 台账与 job 属性一致（{report.Pans}/{report.Scans}/{report.Confirms}/{report.Icons}/{report.ResidualMeters:F2}m/{report.ArrivalMeters:F2}m）");

        var wrongIcon = TeleportFixtures.Surface(target, positionAvailable: false).Add(body, SceneId.Map)
            .Add(body, SceneId.Map).Add(body, SceneId.Map).Add(panel, SceneId.Map).Add(world, SceneId.World);
        var wrongIconReport = Job(view, templates, nodes, "tp_007", wrongIcon).Run();
        check(!wrongIconReport.Ok && wrongIconReport.Confirms == 0 && wrongIcon.Clicks.Count == 0,
            "传送: 目标图标缺失时，附近的其他图标不被点击");

        foreach (var unsafePanel in new[] { TeleportFixtures.MapPanel(8), TeleportFixtures.MapPanel(buttonEnabled: false) })
        {
            var surface = TeleportFixtures.Surface(target).Add(targetBody, SceneId.Map).Add(targetBody, SceneId.Map)
                .Add(targetBody, SceneId.Map).Add(unsafePanel, SceneId.Map);
            var rejected = Job(view, templates, nodes, "tp_007", surface).Run();
            check(!rejected.Ok && rejected.Confirms == 0 && surface.Clicks.Count == 1, "传送: 面板目标错误或按钮未启用时不确认");
        }

        var blocked = TeleportFixtures.Surface(target).Add(targetBody, SceneId.Map).Add(targetBody, SceneId.Map)
            .Add(targetBody, SceneId.Map).Add(panel, SceneId.Map);
        blocked.AllowClick = false;
        check(Job(view, templates, nodes, "tp_007", blocked).Run().Confirms == 0 && blocked.Clicks.Count == 0,
            "传送: 输入拒绝选点后直接结束");

        var sticky = TeleportFixtures.Surface(target).Add(targetBody, SceneId.Map)
            .Add(targetBody, SceneId.Map).Add(targetBody, SceneId.Map).Add(panel, SceneId.Map);
        var stickyReport = Job(view, templates, nodes, "tp_007", sticky).Run();
        check(stickyReport.Reason == "confirm-no-effect" && stickyReport.Confirms == 1,
            $"传送: 面板一直不消失 -> {stickyReport.Reason}，确认仍是 {stickyReport.Confirms} 次（共点击 {sticky.Clicks.Count} 次：图标 + 确认）");
        var noPanelSurface = TeleportFixtures.Surface(target).Add(targetBody, SceneId.Map);
        var noPanel = Job(view, templates, nodes, "tp_007", noPanelSurface).Run();
        check(noPanel.Reason == "confirm-panel-missing" && noPanel.Confirms == 0, $"传送: 面板没出现 -> {noPanel.Reason}，确认 {noPanel.Confirms} 次");
        var notOpenSurface = TeleportFixtures.Surface(target).Add(world, SceneId.World);
        var notOpen = Job(view, templates, nodes, "tp_007", notOpenSurface).Run();
        check(notOpen.Reason == "map-not-open" && notOpenSurface.Clicks.Count == 0,
            $"传送: 场景始终 World -> {notOpen.Reason}，点击 {notOpenSurface.Clicks.Count} 次");
        var commissionSurface = TeleportFixtures.Surface(target).Add(commission, SceneId.Map);
        var unexpected = Job(view, templates, nodes, "tp_007", commissionSurface).Run();
        check(unexpected.Reason == "map-view-unexpected" && commissionSurface.Clicks.Count == 0,
            $"传送: 委托视图 -> {unexpected.Reason}，点击 {commissionSurface.Clicks.Count} 次");
        var strangers = TeleportFixtures.NodeSource(TeleportFixtures.Nodes().Where(n => n.Id != "tp_007").ToArray());
        var invalid = Job(view, templates, strangers, "tp_007", TeleportFixtures.Surface(target).Add(body, SceneId.Map)).Run();
        check(!invalid.Ok && invalid.Reason.StartsWith("node-invalid:", StringComparison.Ordinal) && invalid.Reason.Contains("tp_007", StringComparison.Ordinal)
              && invalid.Steps[^1] == "teleport.fail:node-invalid:tp_007", $"传送: 节点不在包里 -> {invalid.Reason}（末条 {invalid.Steps[^1]}）");
        var mismatchSurface = TeleportFixtures.Surface(target, offsetMeters: 40).Add(targetBody, SceneId.Map).Add(targetBody, SceneId.Map)
            .Add(targetBody, SceneId.Map).Add(panel, SceneId.Map).Add(world, SceneId.World);
        var mismatch = Job(view, templates, nodes, "tp_007", mismatchSurface).Run();
        var meters = double.TryParse(TeleportReasons.Detail(mismatch.Reason), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : -1;
        check(mismatch.Reason.StartsWith("arrival-mismatch:", StringComparison.Ordinal) && Math.Abs(meters - 40) < 0.01,
            $"传送: 落点偏 40m -> {mismatch.Reason}（解析出 {meters:F2}m）");
        var unverifiedSurface = TeleportFixtures.Surface(target).Add(targetBody, SceneId.Map).Add(targetBody, SceneId.Map)
            .Add(targetBody, SceneId.Map).Add(panel, SceneId.Map).Add(world, SceneId.World);
        unverifiedSurface.PositionTicks = 1;
        var unverified = Job(view, templates, nodes, "tp_007", unverifiedSurface).Run();
        check(unverified.Ok && unverified.Reason == "arrival-unverified" && !unverified.ArrivalVerified,
            $"传送: 传送前的旧坐标不参与到达核验 -> Ok={unverified.Ok} reason={unverified.Reason} verified={unverified.ArrivalVerified}");
        var arrivalMap = TeleportFixtures.MapBody(withTargets: true, playerMarker: true);
        var markedTemplates = TeleportFixtures.Templates(arrivalMap.Buffer,
            icons.Where(i => i.Item1 != "tp.tp_007").Append(("map.player", TeleportFixtures.TargetWindow)).ToArray());
        // 合并旧的目标模板与地图玩家标记，用同一份模板驱动点击与落点复核。
        var targetEntry = templates.Templates.First(t => t.Id == "tp.tp_007");
        var templatesJson = markedTemplates.Templates.Append(targetEntry).Select(t =>
            $"{{\"id\":\"{t.Id}\",\"gray\":\"{Convert.ToBase64String(t.Gray)}\"}}");
        TeleportFixtures.Load("arrival-map.json", TeleportFixtures.TemplateJson(string.Join(",", templatesJson)));
        var markerSet = TeleportFixtures.TryLoadByName("arrival-map.json")!;
        var fallback = TeleportFixtures.Surface(target, positionAvailable: false)
            .Add(targetBody, SceneId.Map).Add(targetBody, SceneId.Map).Add(targetBody, SceneId.Map)
            .Add(panel, SceneId.Map).Add(world, SceneId.World).Add(world, SceneId.World)
            .Add(arrivalMap, SceneId.Map).Add(arrivalMap, SceneId.Map);
        var fallbackReport = Job(view, markerSet, nodes, "tp_007", fallback).Run();
        check(fallbackReport.ArrivalVerified && fallbackReport.Ok && fallbackReport.Confirms == 1
            && fallback.Steps.Count(s => s.StartsWith("key:", StringComparison.Ordinal)) == 2,
            "传送: 位置不可用时可重开地图核验并关闭地图，确认仍为一次");

        var resetJob = Job(view, templates, nodes, "tp_007", TeleportFixtures.Surface(target).Add(commission, SceneId.Map));
        resetJob.Run();
        resetJob.Reset();
        check(resetJob.Stage == TeleportStage.EnterMap && resetJob.Pans == 0 && resetJob.Scans == 0 && resetJob.Confirms == 0 && resetJob.Icons == 0,
            $"传送: Reset 回到 {resetJob.Stage} 且计数清零（{resetJob.Pans}/{resetJob.Scans}/{resetJob.Confirms}/{resetJob.Icons}）");
        check(resetJob.Steps.Count == 0 && resetJob.Transform is null, $"传送: Reset 清空台账与变换（steps={resetJob.Steps.Count}）");

        var far = TeleportFixtures.WorldOf(new Vec2(1400, 900));
        var noPanSurface = TeleportFixtures.Surface(far).Add(body, SceneId.Map);
        var noPan = Job(view, templates, nodes, "tp_009", noPanSurface, maxPans: 0).Run();
        check(noPan.Reason == "target-not-in-view" && noPanSurface.Drags.Count == 0,
            $"传送: maxPans=0 -> {noPan.Reason}，拖拽 {noPanSurface.Drags.Count} 次");
        var twoPanSurface = TeleportFixtures.Surface(far).Add(body, SceneId.Map);
        var twoPan = Job(view, templates, nodes, "tp_009", twoPanSurface, maxPans: 2).Run();
        check(twoPan.Reason == "target-not-in-view" && twoPanSurface.Drags.Count == 2 && twoPan.Pans == 2,
            $"传送: maxPans=2 -> {twoPan.Reason}，拖拽 {twoPanSurface.Drags.Count} 次（台账 pans={twoPan.Pans}）");
        check(twoPanSurface.Drags.All(d => d.Steps >= InputDragLimits.MinSteps && d.DelayMs >= InputDragLimits.MinStepDelayMs),
            $"传送: 拖拽步数/步间延时 {twoPanSurface.Drags[0].Steps}/{twoPanSurface.Drags[0].DelayMs} 不低于下限 {InputDragLimits.MinSteps}/{InputDragLimits.MinStepDelayMs}");
        var panTarget = TeleportFixtures.WorldOf(TeleportFixtures.PanTargetPixel);
        var panSurface = TeleportFixtures.Surface(panTarget).Add(targetBody, SceneId.Map).Add(targetBody, SceneId.Map)
            .Add(targetBody, SceneId.Map).Add(shifted, SceneId.Map).Add(shifted, SceneId.Map)
            .Add(TeleportFixtures.MapPanel(8), SceneId.Map).Add(TeleportFixtures.World(), SceneId.World);
        var panReport = Job(view, templates, nodes, "tp_008", panSurface).Run();
        check(panReport.Ok && panReport.Stage == TeleportStage.Done && panReport.Scans >= 2 && panReport.Pans == 1 && panSurface.Drags.Count == 1,
            $"传送: 拖一次后增量重标定仍到达（reason={panReport.Reason} scans={panReport.Scans} pans={panReport.Pans} 拖拽={panSurface.Drags.Count}）");

        var duplicated = TeleportFixtures.Duplicated();
        var single = TeleportFixtures.Templates(duplicated.Buffer, (TeleportFixtures.IconIds[0], TeleportFixtures.IconWindows[0]));
        var ambiguous = Job(view, single, nodes, "tp_001", TeleportFixtures.Surface(target).Add(duplicated, SceneId.Map), policy: NodePolicy.Scan).Run();
        check(ambiguous.Reason == "node-ambiguous" && ambiguous.Stage == TeleportStage.Failed,
            $"传送: 两个候选映射同一 id -> {ambiguous.Reason}，阶段 {ambiguous.StageName}（零点击）");
        var notFound = Job(view, single, nodes, "tp_009", TeleportFixtures.Surface(far).Add(duplicated, SceneId.Map), policy: NodePolicy.Scan).Run();
        check(notFound.Reason == "node-not-found", $"传送: 扫描策略下无候选 -> {notFound.Reason}");
    }

    private static TeleportJob Job(TeleportMapView view, TeleportTemplateSet templates, ITeleportNodeSource nodes, string targetId,
        ITeleportSurface surface, int maxPans = 4, NodePolicy policy = NodePolicy.Calibrated)
        => new(Options(maxPans, policy), view, templates, nodes, targetId, surface);

    private static TeleportOptions Options(int maxPans, NodePolicy policy) => new()
    {
        NodePolicy = policy, MaxPans = maxPans, ScanStepX = TeleportFixtures.ScanStepX, ScanStepY = TeleportFixtures.ScanStepY,
        ConfirmTimeoutMs = 300, TimeoutMs = TeleportLimits.MinTimeoutMs,
    };

    /// <summary>扫描异常 -> 原因字面量（没抛也算一种结果，由断言自己判红）。</summary>
    private static string Catch(Func<object?> action)
    {
        try
        {
            action();
            return "no-throw";
        }
        catch (ScanGridException error)
        {
            return error.Reason;
        }
        catch (ScanTimeoutException error)
        {
            return error.Reason;
        }
    }

    private static double Best(IReadOnlyList<TeleportCandidate> items) => items.Count == 0 ? 0 : items.Max(c => c.Score);

    private static double Lowest(IReadOnlyList<TeleportCandidate> items) => items.Count == 0 ? 0 : items.Min(c => c.Score);

    private static int IndexOf(IReadOnlyList<string> steps, string prefix)
    {
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i].StartsWith(prefix, StringComparison.Ordinal)) return i;
        }

        return -1;
    }

    private static string? FindRepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }

        return null;
    }
}
