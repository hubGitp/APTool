using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Maps;
using XingYuan.Core.Vision;

namespace XingYuan.Core.Tasks;

/// <summary>
/// 传送全流程状态机（段 2）：开图 → 判视图 → 扫描/自标定 → 选中 → **确认只点一次** → 等加载 → 到达校验。
/// 所有闸门都在点击之前；确认之后的失败一律不改“已确认”这个事实，重试必须由人重新发起。
/// </summary>
public sealed partial class TeleportJob
{
    public const string StepOpenMap = "teleport.open_map";
    public const string StepScan = "teleport.scan";
    public const string StepCalibrate = "teleport.calibrate";
    public const string StepPan = "teleport.pan";
    public const string StepSelect = "teleport.select";
    public const string StepConfirm = "teleport.confirm";
    public const string StepArrive = "teleport.arrive";
    public const string StepUnverified = "teleport.arrival_unverified";
    public const string StepFail = "teleport.fail";
    public const string StepClamp = "teleport.clamp";

    private readonly TeleportOptions _options;
    private readonly TeleportMapView _view;
    private readonly TeleportTemplateSet _templates;
    private readonly ITeleportNodeSource _nodes;
    private readonly ITeleportSurface _surface;
    private readonly string _targetId;
    private readonly List<string> _steps = new();
    private ViewTransform? _transform;
    private FrameMeta _selectedFrame;
    private long _confirmedAt;
    private long _confirmedFrameTicks;
    private IReadOnlyList<TeleportCandidate> _candidates = Array.Empty<TeleportCandidate>();

    public TeleportJob(
        TeleportOptions options, TeleportMapView view, TeleportTemplateSet templates,
        ITeleportNodeSource nodes, string targetId, ITeleportSurface surface)
    {
        _options = options.Clamp(out var notes);
        _view = view;
        _templates = templates;
        _nodes = nodes;
        _targetId = targetId;
        _surface = surface;
        foreach (var note in notes) Record(StepClamp, note);
        if (templates.Synthetic) Record(StepClamp, "templates=synthetic-v1");
    }

    public TeleportStage Stage { get; private set; } = TeleportStage.EnterMap;

    public int Pans { get; private set; }

    public int Scans { get; private set; }

    public int Confirms { get; private set; }

    public int Icons { get; private set; }

    public double ResidualMeters { get; private set; }

    public double ArrivalMeters { get; private set; }

    public bool ArrivalVerified { get; private set; }

    public TeleportOptions Options => _options;

    public IReadOnlyList<string> Steps => _steps;

    public ViewTransform? Transform => _transform;

    /// <summary>中断代次变化后由调用方执行：清空全部记忆（变换、候选、计数）与阶段，重新从开图开始。</summary>
    public void Reset()
    {
        Stage = TeleportStage.EnterMap;
        Pans = Scans = Confirms = Icons = 0;
        ResidualMeters = ArrivalMeters = 0;
        ArrivalVerified = false;
        _transform = null;
        _selectedFrame = default;
        _confirmedAt = 0;
        _confirmedFrameTicks = 0;
        _candidates = Array.Empty<TeleportCandidate>();
        _steps.Clear();
    }

    public TeleportReport Run()
    {
        if (!_nodes.TryFind(_targetId, out var node)) return Fail(TeleportReasons.NodeInvalidOf(_targetId));

        if (_options.OpenMap)
        {
            if (!_surface.KeyPress(_options.OpenMapKey)) return Fail(TeleportReasons.MapNotOpen);
            Record(StepOpenMap, _options.MapId);
        }

        Stage = TeleportStage.EnsureMapView;
        if (AwaitMapBody() is { } mapReason) return Fail(mapReason);

        var target = _view.SelectedTarget(node.Id);
        if (target is null) return Fail(TeleportReasons.AnchorsMissingOf($"tp.selected.{node.Id}"));

        Stage = TeleportStage.Calibrate;
        if (Calibrate() is { } calibrationReason) return Fail(calibrationReason);

        Stage = TeleportStage.Locate;
        if (LocateAndSelect(node) is { } locateReason) return Fail(locateReason);

        Stage = TeleportStage.Confirm;
        if (Confirm(target) is { } confirmReason) return Fail(confirmReason);
        if (AwaitPanelClose() is { } panelReason) return Fail(panelReason);

        Stage = TeleportStage.WaitLoading;
        if (AwaitArrival() is { } arrivalReason) return Fail(arrivalReason);

        Stage = TeleportStage.Verify;
        if (Verify(node) is { } verifyReason) return Fail(verifyReason);

        Stage = TeleportStage.Done;
        Record(ArrivalVerified ? StepArrive : StepUnverified, _targetId);
        return Report(true, ArrivalVerified ? TeleportReasons.Arrived : TeleportReasons.ArrivalUnverified);
    }

    /// <summary>模板 id → 节点 id：<c>tp.tp_007_locked</c> → <c>tp_007</c>。身份靠命名约定，不靠额外字段。</summary>
    public static string? NodeIdOf(string templateId)
    {
        if (!templateId.StartsWith(TeleportTemplateSet.ClickablePrefix, StringComparison.Ordinal)) return null;
        var id = templateId[TeleportTemplateSet.ClickablePrefix.Length..];
        if (id.EndsWith(TeleportTemplateSet.LockedSuffix, StringComparison.Ordinal))
        {
            id = id[..^TeleportTemplateSet.LockedSuffix.Length];
        }

        return id.Length == 0 ? null : id;
    }

    private bool TryTakeFrame(out FrameLease lease)
    {
        for (var i = 0; i < 3; i++)
        {
            if (_surface.TryGetFrame(out lease, out _)) return true;
            _surface.Wait(80);
        }

        lease = default;
        return false;
    }

    private void Record(string step, string? detail)
    {
        _steps.Add(string.IsNullOrEmpty(detail) ? step : $"{step}:{detail}");
        _surface.Record(step, detail);
    }

    private TeleportReport Fail(string reason)
    {
        Stage = TeleportStage.Failed;
        Record(StepFail, reason);
        return Report(false, reason);
    }

    private TeleportReport Report(bool ok, string reason) => new(
        ok, reason, Stage, Pans, Scans, Confirms, Icons, ResidualMeters, ArrivalMeters, ArrivalVerified, _steps.ToArray());
}
