using XingYuan.Core.Maps;
using XingYuan.Core.Vision;

namespace XingYuan.Core.Tasks;

public sealed partial class TeleportJob
{
    private const string PlayerMarkerTemplate = "map.player";

    private string? VerifyByMap(MapTeleport node)
    {
        if (_surface.Scene != SceneId.World || !_surface.Stable
            || _templates.Blacklist.Contains(PlayerMarkerTemplate)
            || !_templates.Templates.Any(t => t.Id == PlayerMarkerTemplate)) return null;

        if (!_surface.KeyPress(_options.OpenMapKey)) return null;
        var mapReady = AwaitMapBody(_options.ConfirmTimeoutMs) is null;
        if (!mapReady) return null;

        try
        {
            if (!TryTakeFrame(out var lease)) return null;
            using (lease)
            {
                if (_surface.Scene != SceneId.Map || _view.Classify(lease.Buffer) != MapViewKind.MapBody
                    || _view.HasConfirmPanel(lease.Buffer) || Scan(lease.Buffer) is not null) return null;

                var markers = _candidates.Where(candidate => candidate.TemplateId == PlayerMarkerTemplate).ToArray();
                var pairs = PairsOf(_candidates);
                var report = TeleportCalibration.Fit(pairs.Pixels, pairs.World,
                    prior: null, _options.ArrivalToleranceM * 2);
                if (markers.Length != 1 || !report.Ok) return null;

                ArrivalMeters = Vec2.Distance(report.Transform.ToWorld(markers[0].ReferenceCenter), node.Planar);
                ArrivalVerified = true;
                return ArrivalReason();
            }
        }
        finally
        {
            if (_surface.Scene == SceneId.Map) _surface.KeyPress(_options.OpenMapKey);
        }
    }

    private string? ArrivalReason() => ArrivalMeters <= _options.ArrivalToleranceM
        ? null
        : TeleportReasons.ArrivalMismatchOf(ArrivalMeters);
}
