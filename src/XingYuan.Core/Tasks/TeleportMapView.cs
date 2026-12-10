using XingYuan.Core.Frames;
using XingYuan.Core.Vision;

namespace XingYuan.Core.Tasks;

/// <summary>地图界面当前是哪个视图。区分“地图本体”与“委托/传送详情”是防止在后面那种视图上扫图标。</summary>
public enum MapViewKind
{
    Unknown = 0,
    MapBody = 1,
    Commission = 2,
}

/// <summary>
/// 地图视图判据。全部从 <see cref="SceneAnchorSet"/> 派生（<c>map.title</c> / <c>map.commission</c> / <c>tp.confirm_*</c>），
/// 缺一个必需锚点就 fail-closed 并报 <c>teleport-anchors-missing:&lt;名&gt;</c> —— 不猜、不降级。
/// </summary>
public sealed class TeleportMapView
{
    public const string TitleAnchor = "map.title";
    public const string CommissionAnchor = "map.commission";
    public const string ConfirmPanelAnchor = "tp.confirm_panel";
    public const string ConfirmButtonAnchor = "tp.confirm_button";
    public const string CancelButtonAnchor = "tp.cancel_button";
    public const string BodyRegionAnchor = "map.body";

    /// <summary>没有 <c>map.body</c> 锚点时用的扫描区域（参考系口径，留出左右面板）。</summary>
    public static readonly RectI DefaultScanRegion = new(200, 140, 1520, 800);

    /// <summary>目标离视口边缘小于它就算“贴边”，先平移再点，别点在被裁掉的图标上。</summary>
    public const int ViewportMargin = 60;

    private readonly SceneAnchorSet _anchors;
    private readonly SceneAnchor _title;
    private readonly SceneAnchor _confirmPanel;
    private readonly SceneAnchor _confirmButton;
    private readonly SceneAnchor _cancelButton;
    private readonly SceneAnchor? _commission;
    private readonly double _threshold;
    private readonly RectI _scanRegion;

    private TeleportMapView(
        SceneAnchorSet anchors, SceneAnchor title, SceneAnchor? commission, SceneAnchor confirmPanel, SceneAnchor confirmButton,
        SceneAnchor cancelButton, double threshold, RectI scanRegion)
    {
        _anchors = anchors;
        _title = title;
        _commission = commission;
        _confirmPanel = confirmPanel;
        _confirmButton = confirmButton;
        _cancelButton = cancelButton;
        _threshold = threshold;
        _scanRegion = scanRegion;
    }

    public RectI ScanRegion => _scanRegion;

    public double Threshold => _threshold;

    public static bool TryCreate(SceneAnchorSet? anchors, out TeleportMapView? view, out string reason)
    {
        view = null;
        if (anchors is null)
        {
            reason = TeleportReasons.AnchorsMissingOf(TitleAnchor);
            return false;
        }

        var required = new[] { TitleAnchor, ConfirmPanelAnchor, ConfirmButtonAnchor, CancelButtonAnchor };
        foreach (var name in required)
        {
            if (Find(anchors, name) is null)
            {
                reason = TeleportReasons.AnchorsMissingOf(name);
                return false;
            }
        }

        var title = Find(anchors, TitleAnchor)!;
        var panel = Find(anchors, ConfirmPanelAnchor)!;
        var button = Find(anchors, ConfirmButtonAnchor)!;
        var cancel = Find(anchors, CancelButtonAnchor)!;
        var body = Find(anchors, BodyRegionAnchor);
        view = new TeleportMapView(
            anchors, title,
            Find(anchors, CommissionAnchor),
            panel,
            button,
            cancel,
            anchors.ThresholdFor(SceneId.Map, title),
            body is null ? DefaultScanRegion : body.ReferenceRect);
        reason = string.Empty;
        return true;
    }

    /// <summary>先按 Map 场景找，再全表找——调用方不必记住锚点挂在哪个场景下。</summary>
    public static SceneAnchor? Find(SceneAnchorSet anchors, string name)
    {
        if (anchors.BandOf(SceneId.Map) is not null)
        {
            foreach (var anchor in anchors.AnchorsOf(SceneId.Map))
            {
                if (string.Equals(anchor.Name, name, StringComparison.Ordinal)) return anchor;
            }
        }

        foreach (var pair in anchors.All)
        {
            foreach (var anchor in pair.Value)
            {
                if (string.Equals(anchor.Name, name, StringComparison.Ordinal)) return anchor;
            }
        }

        return null;
    }

    public double Score(FrameBuffer frame, SceneAnchor anchor)
    {
        Span<byte> sample = stackalloc byte[SceneAnchorSet.GridWidth * SceneAnchorSet.GridHeight];
        SceneAnchorSet.SampleInto(frame, anchor.ReferenceRect, sample);
        return SceneAnchorSet.Similarity(sample, anchor.Gray, anchor.Mean, anchor.Std);
    }

    public double TitleScore(FrameBuffer frame) => Score(frame, _title);

    public double CommissionScore(FrameBuffer frame) => _commission is null ? 0 : Score(frame, _commission);

    public double ConfirmPanelScore(FrameBuffer frame) => Score(frame, _confirmPanel);

    public bool HasConfirmPanel(FrameBuffer frame) => ConfirmPanelScore(frame) >= _threshold;

    public SceneAnchor? SelectedTarget(string nodeId) => Find(_anchors, $"tp.selected.{nodeId}");

    public bool CanConfirm(FrameBuffer frame, SceneAnchor target) =>
        HasConfirmPanel(frame)
        && Score(frame, _confirmButton) >= _anchors.ThresholdFor(SceneId.Map, _confirmButton)
        && Score(frame, target) >= _anchors.ThresholdFor(SceneId.Map, target);

    /// <summary>
    /// 判视图：委托/详情优先判（它的画面里也可能露出标题），两边都不过就是 Unknown。
    /// 调用方拿到 Unknown 时不许点任何东西。
    /// </summary>
    public MapViewKind Classify(FrameBuffer frame)
    {
        if (CommissionScore(frame) >= _threshold) return MapViewKind.Commission;
        if (TitleScore(frame) >= _threshold) return MapViewKind.MapBody;
        return MapViewKind.Unknown;
    }

    /// <summary>确认按钮在帧内的中心点。</summary>
    public Vec2 ConfirmButtonPoint(FrameMeta meta) => PointOf(_confirmButton, meta);

    public Vec2 CancelButtonPoint(FrameMeta meta) => PointOf(_cancelButton, meta);

    public Vec2 PointOf(SceneAnchor anchor, FrameMeta meta)
    {
        var reference = anchor.Click ?? new Vec2(
            anchor.ReferenceRect.X + anchor.ReferenceRect.Width / 2.0,
            anchor.ReferenceRect.Y + anchor.ReferenceRect.Height / 2.0);
        return new Vec2(
            reference.X * meta.Width / SceneAnchorSet.ReferenceWidth,
            reference.Y * meta.Height / SceneAnchorSet.ReferenceHeight);
    }

    /// <summary>目标点是否稳稳落在可扫区域内（贴边不算）。</summary>
    public bool IsInViewport(Vec2 referencePoint) =>
        referencePoint.X >= _scanRegion.X + ViewportMargin
        && referencePoint.X <= _scanRegion.X + _scanRegion.Width - ViewportMargin
        && referencePoint.Y >= _scanRegion.Y + ViewportMargin
        && referencePoint.Y <= _scanRegion.Y + _scanRegion.Height - ViewportMargin;
}
