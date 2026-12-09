using XingYuan.Core.Frames;

namespace XingYuan.Core.Vision;

/// <summary>Dialog 数据不可用的具名理由。模块直接把它当失败理由用，不另包装。</summary>
public sealed class DialogDataException : Exception
{
    public DialogDataException(string reason)
        : base(reason) => Reason = reason;

    public string Reason { get; }
}

/// <summary>一个控件的探测结论。<see cref="Hit"/> 为 false 时一律不许点（fail-closed）。</summary>
public readonly record struct DialogControl(string Name, double Score, bool Hit, Vec2 Click);

/// <summary>一帧的探测结论：页面指纹 + 控件分数 + 过阈值的选项行（按行号升序）。</summary>
public sealed record DialogProbe(
    ulong PageHash,
    IReadOnlyList<DialogControl> Controls,
    IReadOnlyList<InteractionCandidate> Options)
{
    public DialogControl? Control(string name)
    {
        foreach (var control in Controls)
        {
            if (string.Equals(control.Name, name, StringComparison.Ordinal)) return control;
        }

        return null;
    }

    public bool Hit(string name) => Control(name) is { Hit: true };
}

/// <summary>
/// 剧情页控件：把 <c>anchors.json</c> 的 <c>Dialog</c> 场景解释成「页面指纹 + 4 个控件 + 选项条带」。
/// 这里只有采样与打分，不做任何策略判断——点不点、点哪个由 <c>DialogRunner</c> 决定。
///
/// <para>
/// 为什么不新建数据文件：<c>anchors.json</c> 已有加载器与唯一的生成工具，Dialog 场景顺带让 1-1 的
/// 分类器认识剧情页（`dialog` 0/2 → 2/2）。真机帧到位后只换数据，这个类不用改。
/// </para>
/// </summary>
public sealed class DialogControls
{
    public const SceneId Scene = SceneId.Dialog;
    public const string PageAnchor = "page.body";
    public const string CloseControl = "ctl.close";
    public const string SkipControl = "ctl.skip";
    public const string AutoControl = "ctl.auto";
    public const string OptionAnchor = "option.row";

    private static readonly string[] Required = [PageAnchor, CloseControl, SkipControl, AutoControl, OptionAnchor];

    private readonly SceneAnchorSet _set;
    private readonly SceneAnchor? _page;
    private readonly List<(SceneAnchor Anchor, double Threshold)> _controls = [];
    private readonly InteractTemplateSet _options = new();
    private readonly double _optionThreshold;

    private DialogControls(SceneAnchorSet set, InteractionBand band)
    {
        _set = set;
        Band = band;

        foreach (var anchor in set.AnchorsOf(Scene))
        {
            if (string.Equals(anchor.Name, PageAnchor, StringComparison.Ordinal))
            {
                _page = anchor;
            }
            else if (!string.Equals(anchor.Name, OptionAnchor, StringComparison.Ordinal))
            {
                _controls.Add((anchor, set.ThresholdFor(Scene, anchor)));
            }
        }

        var option = set.AnchorsOf(Scene).First(a => string.Equals(a.Name, OptionAnchor, StringComparison.Ordinal));
        _optionThreshold = set.ThresholdFor(Scene, option);
        _options.Add(new InteractTemplate(OptionAnchor, option.Gray)).SetThreshold(_optionThreshold).SetBand(band);
    }

    public InteractionBand Band { get; }

    public string Source => _set.SourceOf(Scene) ?? "unknown";

    public int ControlCount => _controls.Count;

    public static DialogControls Load(string path) => From(SceneAnchorSet.Load(path));

    /// <summary>从锚点集派生。缺控件/条带非法一律抛 <see cref="DialogDataException"/>，绝不带病开工。</summary>
    public static DialogControls From(SceneAnchorSet set)
    {
        if (set.AnchorsOf(Scene).Count == 0) throw new DialogDataException("dialog-controls-missing:Dialog");

        foreach (var name in Required)
        {
            if (!set.AnchorsOf(Scene).Any(a => string.Equals(a.Name, name, StringComparison.Ordinal)))
            {
                throw new DialogDataException($"dialog-controls-missing:{name}");
            }
        }

        if (set.BandOf(Scene) is not { } band) throw new DialogDataException($"dialog-controls-missing:{Scene}.band");
        if (!band.IsValid) throw new DialogDataException($"band-invalid:{band}");

        // 选项行高必须是 18（锚点格高）的整数倍：否则 32×18 采样格与行边界错相，
        // 同一行每帧取到的格子都在漂，分数天然低 0.1 以上（1-4 实测）。
        if (band.RowHeight % SceneAnchorSet.GridHeight != 0)
        {
            throw new DialogDataException($"band-invalid:row-height:{band.RowHeight}");
        }

        return new DialogControls(set, band);
    }

    public DialogProbe Probe(FrameBuffer frame)
    {
        var meta = frame.Meta;
        var hash = 0UL;
        if (_page is { } page)
        {
            Span<byte> sample = stackalloc byte[SceneAnchorSet.GridWidth * SceneAnchorSet.GridHeight];
            SceneAnchorSet.SampleInto(frame, page.ReferenceRect, sample);
            hash = Fnv(sample);
        }

        var controls = new List<DialogControl>(_controls.Count);
        foreach (var (anchor, threshold) in _controls)
        {
            var score = _set.Score(frame, anchor);
            controls.Add(new DialogControl(anchor.Name, score, score >= threshold, ClickPoint(anchor, meta)));
        }

        var options = new List<InteractionCandidate>();
        foreach (var candidate in _options.Scan(frame, Band))
        {
            if (candidate.Score >= _optionThreshold) options.Add(candidate);
        }

        // Scan 已按行号产出，这里再兜一层排序：上层「取第 N 个存在的行」依赖顺序。
        options.Sort((left, right) => left.RowIndex.CompareTo(right.RowIndex));
        return new DialogProbe(hash, controls, options);
    }

    /// <summary>参考坐标 → 帧内像素坐标（与 <see cref="InteractionCandidate.FrameCenter"/> 同口径）。</summary>
    public static Vec2 ClickPoint(SceneAnchor anchor, FrameMeta meta)
    {
        var point = anchor.Click ?? new Vec2(
            anchor.ReferenceRect.X + anchor.ReferenceRect.Width / 2.0,
            anchor.ReferenceRect.Y + anchor.ReferenceRect.Height / 2.0);
        return new Vec2(
            point.X * meta.Width / SceneAnchorSet.ReferenceWidth,
            point.Y * meta.Height / SceneAnchorSet.ReferenceHeight);
    }

    private static ulong Fnv(ReadOnlySpan<byte> values)
    {
        var hash = 14695981039346656037UL;
        foreach (var value in values)
        {
            hash ^= value;
            hash *= 1099511628211UL;
        }

        return hash;
    }
}
