using System.Diagnostics;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Maps;
using XingYuan.Core.Vision;

namespace XingYuan.Core.Tasks;

/// <summary>
/// 状态机各阶段的实现。拆成 partial 文件只为守住“单个文件 ≤300 行”：流程读起来仍是一条直线。
/// </summary>
public sealed partial class TeleportJob
{
    /// <summary>等到“地图本体 + 画面稳定”。委托/详情视图直接判失败，别在后面那种视图上扫图标。</summary>
    private string? AwaitMapBody(int? timeoutMs = null)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds <= (timeoutMs ?? _options.TimeoutMs))
        {
            if (_surface.TryGetFrame(out var lease, out _))
            {
                using (lease)
                {
                    if (_surface.Scene == SceneId.Map)
                    {
                        var kind = _view.Classify(lease.Buffer);
                        if (kind == MapViewKind.Commission) return TeleportReasons.MapViewUnexpected;
                        if (kind == MapViewKind.MapBody && _surface.Stable) return null;
                    }
                }
            }

            _surface.Wait(120);
        }

        return TeleportReasons.MapNotOpen;
    }

    /// <summary>扫描 + 自标定。标定优先模式下配不上就报具名原因，绝不拿上一次的变换凑数。</summary>
    private string? Calibrate()
    {
        if (!TryTakeFrame(out var lease)) return TeleportReasons.NoFrame;
        string? scanned;
        using (lease)
        {
            if (_surface.Scene != SceneId.Map || _view.Classify(lease.Buffer) != MapViewKind.MapBody
                || _view.HasConfirmPanel(lease.Buffer)) return TeleportReasons.MapViewUnexpected;
            scanned = Scan(lease.Buffer);
        }
        if (scanned is not null) return scanned;
        if (_options.NodePolicy == NodePolicy.Scan) return null;

        var pairs = PairsOf(_candidates);
        var report = TeleportCalibration.Fit(pairs.Pixels, pairs.World, _transform, _options.ArrivalToleranceM * 2);
        if (!report.Ok) return report.Reason;
        Apply(report);
        return null;
    }

    private string? LocateAndSelect(MapTeleport node)
    {
        while (true)
        {
            if (!TryTakeFrame(out var lease)) return TeleportReasons.NoFrame;
            using (lease)
            {
                if (_surface.Scene != SceneId.Map || _view.Classify(lease.Buffer) != MapViewKind.MapBody
                    || _view.HasConfirmPanel(lease.Buffer)) return TeleportReasons.MapViewUnexpected;
                if (Scan(lease.Buffer) is { } scanReason) return scanReason;

                var matches = _candidates.Where(c => NodeIdOf(c.TemplateId) == node.Id).ToArray();
                if (matches.Length > 1) return TeleportReasons.NodeAmbiguous;
                if (matches.Length == 1)
                {
                    var target = matches[0];
                    if (!_templates.IsClickable(target.TemplateId)) return TeleportReasons.NodeInvalidOf(node.Id);
                    if (_candidates.Any(other => other.TemplateId != target.TemplateId
                        && TeleportTemplateSet.Iou(target.Window, other.Window) >= TeleportTemplateSet.DedupIou))
                        return TeleportReasons.NodeAmbiguous;
                    if (_view.IsInViewport(target.ReferenceCenter))
                    {
                        Stage = TeleportStage.Select;
                        var point = ToFrame(target.ReferenceCenter, lease.Meta);
                        if (!_surface.ClickFramePixel(lease.Meta, point.X, point.Y)) return TeleportReasons.NoFrame;
                        _selectedFrame = lease.Meta;
                        Record(StepSelect, $"node={node.Id} at={point.X:0.#},{point.Y:0.#}");
                        return null;
                    }

                    if (Pans >= _options.MaxPans) return TeleportReasons.TargetNotInView;
                    if (Pan(target.ReferenceCenter, lease.Meta) is { } panReason) return panReason;
                }
                else
                {
                    if (_options.NodePolicy != NodePolicy.Calibrated || _transform is not { } transform)
                        return TeleportReasons.NodeNotFound;

                    if (!TeleportCalibration.TryProject(transform, node.Planar, out var point))
                        return TeleportReasons.CalibrationDegenerate;
                    if (Pans >= _options.MaxPans) return TeleportReasons.TargetNotInView;
                    if (_view.IsInViewport(point)) return TeleportReasons.NodeNotFound;
                    if (Pan(point, lease.Meta) is { } panReason) return panReason;
                }
            }

            _surface.Wait(_options.PanSettleMs);
            if (Calibrate() is { } calibrationReason) return calibrationReason;
            Stage = TeleportStage.Locate;
        }
    }

    private string? Pan(Vec2 target, FrameMeta meta)
    {
        var center = RegionCenter();
        var dx = Math.Clamp(target.X - center.X, -_options.PanStepPx, _options.PanStepPx);
        var dy = Math.Clamp(target.Y - center.Y, -_options.PanStepPx, _options.PanStepPx);
        var start = ToFrame(center, meta);
        var end = ToFrame(new Vec2(center.X - dx, center.Y - dy), meta);
        Stage = TeleportStage.Pan;
        if (!_surface.DragFramePixel(meta, start.X, start.Y, end.X, end.Y, 8, 16)) return TeleportReasons.NoFrame;
        Pans++;
        Record(StepPan, $"dx={dx:0} dy={dy:0} pans={Pans}");
        return null;
    }

    private string? Confirm(SceneAnchor target)
    {
        if (Confirms >= TeleportLimits.MaxConfirms) return TeleportReasons.ConfirmNoEffect;

        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds <= _options.ConfirmTimeoutMs)
        {
            if (_surface.TryGetFrame(out var lease, out _))
            {
                using (lease)
                {
                    if (lease.Meta.TimestampTicks > _selectedFrame.TimestampTicks
                        && lease.Meta.ClientRect == _selectedFrame.ClientRect
                        && _view.CanConfirm(lease.Buffer, target))
                    {
                        var point = _view.ConfirmButtonPoint(lease.Meta);
                        if (!_surface.ClickFramePixel(lease.Meta, point.X, point.Y)) return TeleportReasons.ConfirmNoEffect;
                        _confirmedAt = Clock.NowTicks();
                        _confirmedFrameTicks = lease.Meta.TimestampTicks;
                        Confirms++;
                        Record(StepConfirm, _targetId);
                        return null;
                    }
                }
            }

            _surface.Wait(120);
        }

        return TeleportReasons.ConfirmPanelMissing;
    }

    private string? AwaitPanelClose()
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds <= _options.ConfirmTimeoutMs)
        {
            if (_surface.TryGetFrame(out var after, out _))
            {
                using (after)
                {
                    if (after.Meta.TimestampTicks > _confirmedFrameTicks && !_view.HasConfirmPanel(after.Buffer))
                        return null;
                }
            }

            _surface.Wait(120);
        }

        return TeleportReasons.ConfirmNoEffect;
    }

    private string? AwaitArrival()
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds <= _options.TimeoutMs)
        {
            if (_surface.TryGetFrame(out var lease, out _))
            {
                using (lease)
                {
                    if (lease.Meta.TimestampTicks > _confirmedFrameTicks && _surface.Scene == SceneId.World && _surface.Stable) return null;
                }
            }

            _surface.Wait(150);
        }

        return TeleportReasons.ArrivalUnconfirmed;
    }

    private string? Verify(MapTeleport node)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds <= _options.ArrivalSettleMs)
        {
            if (_surface.TryPosition(out var snapshot)
                && snapshot.TimestampTicks > _confirmedAt && snapshot.MapId == _options.MapId)
            {
                var dx = snapshot.WorldX - node.X;
                var dz = snapshot.WorldZ - node.Z;
                ArrivalMeters = Math.Sqrt(dx * dx + dz * dz);
                ArrivalVerified = true;
                return ArrivalReason();
            }

            _surface.Wait(100);
        }

        return VerifyByMap(node);
    }

    private string? Scan(FrameBuffer frame)
    {
        try
        {
            _candidates = _templates.Scan(
                frame, _view.ScanRegion, _options.ScanStepX, _options.ScanStepY,
                _options.ScanMinScore, _options.ScanTimeoutMs, out var rawCount);
            Scans++;
            Record(StepScan, $"raw={rawCount} kept={_candidates.Count}");
            return null;
        }
        catch (ScanGridException error)
        {
            return $"{error.Reason}:{error.Detail}";
        }
        catch (ScanTimeoutException error)
        {
            return $"{error.Reason}:{error.ElapsedMs}ms/{error.BudgetMs}ms";
        }
    }

    private (List<Vec2> Pixels, List<Vec2> World) PairsOf(IReadOnlyList<TeleportCandidate> candidates)
    {
        var pixels = new List<Vec2>();
        var world = new List<Vec2>();
        foreach (var candidate in candidates)
        {
            var id = NodeIdOf(candidate.TemplateId);
            if (id is null || !_nodes.TryFind(id, out var node)) continue;
            pixels.Add(candidate.ReferenceCenter);
            world.Add(node.Planar);
        }

        return (pixels, world);
    }

    private void Apply(CalibrationReport report)
    {
        _transform = report.Transform;
        Icons = report.Icons;
        ResidualMeters = report.ResidualMeters;
        Record(StepCalibrate, $"icons={report.Icons} residual={report.ResidualMeters:0.##}m");
    }

    private Vec2 RegionCenter() => new(
        _view.ScanRegion.X + _view.ScanRegion.Width / 2.0,
        _view.ScanRegion.Y + _view.ScanRegion.Height / 2.0);

    /// <summary>参考系坐标 → 帧内像素（与 <see cref="SceneAnchorSet.SampleInto"/> 同一套缩放口径）。</summary>
    internal static Vec2 ToFrame(Vec2 reference, FrameMeta meta) => new(
        reference.X * meta.Width / SceneAnchorSet.ReferenceWidth,
        reference.Y * meta.Height / SceneAnchorSet.ReferenceHeight);
}
