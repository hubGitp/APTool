using System.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

namespace XingYuan.Core.Localization;

/// <summary>
/// 定位器阈值。默认值就是产品口径（§4.6 / §4.11），改这里等于改契约，
/// 必须同步文档与第 34 组断言，否则「阈值调松了但断言还绿」这种假账会漏过去。
/// </summary>
public sealed record LocatorOptions
{
    public static LocatorOptions Default { get; } = new();

    /// <summary>单峰 ZNCC 下限，低于它就是 locator-low-confidence。</summary>
    public double MinScore { get; init; } = 0.55;

    /// <summary>最高峰 / 次高峰 的比值下限，低于它就是 locator-ambiguous-peak。</summary>
    public double AmbiguityRatio { get; init; } = 1.15;

    /// <summary>对外置信度下限（与 IsReliable 的 0.6 不是一回事：这里判「能不能用」，那里判「可不可以开任务」）。</summary>
    public double MinConfidence { get; init; } = 0.35;

    /// <summary>粗搜步长（底图像素）。</summary>
    public int CoarseStep { get; init; } = 8;

    /// <summary>上一帧有效位置周围的局部搜索半径（底图像素）。</summary>
    public int LocalWindow { get; init; } = 48;

    /// <summary>上一帧位置的有效期：超过它就不再走局部搜索（人已经跑远了）。</summary>
    public int LocalMemoryMs { get; init; } = 3000;

    /// <summary>是否要求场景必须是 World：小地图只在世界里出现，别处匹配出来的都是假峰。</summary>
    public bool RequireWorldScene { get; init; } = true;

    /// <summary>朝向搜索的角度分辨率（度）。</summary>
    public double FacingStepDegrees { get; init; } = 5.0;

    public int SearchBudgetMs { get; init; } = 160;
}

/// <summary>一次定位的结果。失败时 Position 一定是 Unknown，Reason 是 §4.5 的具名原因。</summary>
public readonly record struct LocatorResult(
    bool Ok,
    string Reason,
    PositionSnapshot Position,
    double Score,
    double SecondScore,
    int Candidates,
    double ElapsedMs)
{
    public static LocatorResult Fail(string reason) => Fail(reason, 0, 0);

    public static LocatorResult Fail(string reason, int candidates, double elapsedMs)
        => new(false, reason, PositionSnapshot.Unknown, 0, 0, candidates, elapsedMs);
}

/// <summary>定位器累计指标，直接落到 StateSnapshot 的 locator.* 字段（§4.11 第 15 条）。</summary>
public sealed class LocatorStats
{
    public long Attempts;
    public long Succeeded;
    public long Failed;
    public double TotalElapsedMs;
    public double MaxElapsedMs;
    public string LastReason = string.Empty;

    public double AvgElapsedMs => Attempts == 0 ? 0 : TotalElapsedMs / Attempts;
}

/// <summary>
/// 小地图定位器（§4.4，形态 A：纯函数 + 常数内存）。
/// 输入是主帧的 ROI，输出一定是一个 PositionSnapshot 或一条具名失败原因——
/// 「拿不准」永远走失败分支，不让低置信坐标流到任务层去误导寻路。
/// </summary>
public sealed partial class MinimapLocator
{
    private readonly MinimapBasemap _basemap;
    private readonly LocatorCalibration _calibration;
    private readonly LocatorOptions _options;
    private readonly SceneAnchor? _arrow;
    private Vec2? _last;
    private long _lastTicks;
    private (int Sequence, long Ticks, int Width, int Height) _cachedFor;
    private LocatorResult _cached;

    private MinimapLocator(MinimapBasemap basemap, LocatorCalibration calibration, SceneAnchor? arrow, LocatorOptions options)
    {
        _basemap = basemap;
        _calibration = calibration;
        _options = options;
        _arrow = arrow;
        // 箭头模板的均值/标准差在 EstimateFacing 里按每次旋转采样现算，这里不复用。
    }

    public static LocatorOptions DefaultOptions => LocatorOptions.Default;

    public LocatorCalibration Calibration => _calibration;
    public MinimapBasemap Basemap => _basemap;
    public LocatorStats Stats { get; } = new();

    /// <summary>装配定位器。任何一环缺失都返回具名原因，绝不「带病启动」。</summary>
    public static bool TryCreate(
        MinimapBasemap? basemap,
        LocatorCalibration? calibration,
        SceneAnchor? arrowTemplate,
        out MinimapLocator? locator,
        out string reason,
        LocatorOptions? options = null)
    {
        locator = null;
        if (calibration is null)
        {
            reason = LocatorReasons.Detail(LocatorReasons.CalibrationMissing, "calibration");
            return false;
        }

        if (basemap is null)
        {
            reason = LocatorReasons.Detail(LocatorReasons.CalibrationMissing, "basemap");
            return false;
        }

        var check = calibration.Validate();
        if (!check.Ok)
        {
            reason = check.Reason;
            return false;
        }

        if (basemap.Width != calibration.BasemapWidth || basemap.Height != calibration.BasemapHeight)
        {
            reason = LocatorReasons.Detail(LocatorReasons.CalibrationDegenerate, "basemap-size");
            return false;
        }

        locator = new MinimapLocator(basemap, calibration, arrowTemplate, options ?? LocatorOptions.Default);
        reason = string.Empty;
        return true;
    }

    /// <summary>上一帧位置失效（场景切换 / 任务结束）。复位后下一次一定走全局搜索。</summary>
    public void Reset()
    {
        _last = null;
        _lastTicks = 0;
        _cachedFor = default;
        _cached = default;
    }

    public static RectI RoiOf(LocatorCalibration calibration, int frameWidth)
        => Coordinates.ScaleFrom1080p(calibration.MinimapRect, frameWidth);

    /// <summary>
    /// 对一帧做主定位。纯函数口径：同一帧重复调用返回同一结果（内部按帧键缓存），
    /// 不读墙钟、不依赖调用顺序——否则离线基准复现不了。
    /// </summary>
    public LocatorResult Locate(FrameBuffer frame, SceneId scene, long nowTicks, CancellationToken ct = default)
    {
        Stats.Attempts++;
        var watch = Stopwatch.StartNew();

        if (_options.RequireWorldScene && scene != SceneId.World)
        {
            return Record(LocatorResult.Fail(LocatorReasons.NotInScene), watch);
        }

        var key = (frame.Meta.Sequence, frame.Meta.TimestampTicks, frame.Meta.Width, frame.Meta.Height);
        if (_cachedFor == key && _cached.Reason == string.Empty)
        {
            return _cached;
        }

        var roi = RoiOf(_calibration, frame.Meta.Width);
        if (!Coordinates.ClampRoi(roi, frame.Meta.Width, frame.Meta.Height).Equals(roi) || roi.IsEmpty)
        {
            return Record(LocatorResult.Fail(LocatorReasons.RoiOutOfFrame), watch);
        }

        var health = MinimapHealth.Check(frame, _calibration.MinimapRect);
        if (!health.Ok)
        {
            return Record(LocatorResult.Fail(health.Reason), watch);
        }

        Span<byte> roiGrid = stackalloc byte[SceneAnchorSet.GridWidth * SceneAnchorSet.GridHeight];
        SceneAnchorSet.SampleInto(frame, _calibration.MinimapRect, roiGrid);
        (var roiMean, var roiStd) = MeanStd(roiGrid);
        if (roiStd < 1e-6)
        {
            return Record(LocatorResult.Fail(LocatorReasons.Detail(LocatorReasons.Occluded, "flat")), watch);
        }

        var patchPx = _calibration.MinimapRect.Width * _calibration.MinimapMetersPerPixel * _basemap.PxPerM;
        if (patchPx < 8 || patchPx > Math.Min(_basemap.Width, _basemap.Height))
        {
            return Record(LocatorResult.Fail(LocatorReasons.Detail(LocatorReasons.CalibrationDegenerate, "patch")), watch);
        }

        Vec2? seed = null;
        if (_last is { } last && XingYuan.Core.Diagnostics.Clock.TicksToMs(nowTicks - _lastTicks) <= _options.LocalMemoryMs)
        {
            seed = last;
        }

        var budget = new SearchBudget(watch, Math.Clamp(_options.SearchBudgetMs, 1, 250), ct);
        (var peak, var second, var candidates) = Search(roiGrid, roiMean, roiStd, patchPx, seed, budget);
        var ratio = Ratio(peak, second);
        var confidence = Confidence(peak.Score, ratio);

        if (!budget.Expired && seed is not null && Rejected(peak, ratio, confidence))
        {
            // 记忆窗口给出的结论会被拒绝（人物可能刚被传送/瞬移）：回全局再搜一次，不拿低分结果充数。
            (peak, second, candidates) = Search(roiGrid, roiMean, roiStd, patchPx, null, budget);
            ratio = Ratio(peak, second);
            confidence = Confidence(peak.Score, ratio);
        }

        if (budget.Expired)
            return Record(LocatorResult.Fail(LocatorReasons.SearchBudget, candidates, watch.Elapsed.TotalMilliseconds), watch);

        if (peak.Score < _options.MinScore)
        {
            return Record(LocatorResult.Fail(
                LocatorReasons.Detail(LocatorReasons.LowConfidence, peak.Score.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)),
                candidates,
                watch.Elapsed.TotalMilliseconds), watch);
        }

        if (ratio < _options.AmbiguityRatio)
        {
            return Record(LocatorResult.Fail(
                LocatorReasons.Detail(LocatorReasons.AmbiguousPeak, ratio.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)),
                candidates,
                watch.Elapsed.TotalMilliseconds), watch);
        }

        if (confidence < _options.MinConfidence)
        {
            return Record(LocatorResult.Fail(
                LocatorReasons.Detail(LocatorReasons.LowConfidence, confidence.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)),
                candidates,
                watch.Elapsed.TotalMilliseconds), watch);
        }

        var world = _calibration.BasemapPixelToWorld(peak.U, peak.V);
        var facing = MatchFacing(frame);
        var position = new PositionSnapshot(world.X, world.Y, facing.GetValueOrDefault(), "world", confidence, frame.Meta.TimestampTicks)
        {
            MapId = _calibration.MapId,
            FacingAvailable = facing.HasValue,
        };

        _last = new Vec2(peak.U, peak.V);
        _lastTicks = nowTicks;
        var result = new LocatorResult(true, string.Empty, position, peak.Score, second.Score, candidates, watch.Elapsed.TotalMilliseconds);
        _cachedFor = key;
        _cached = result;
        return Record(result, watch);
    }

    private static double Ratio(Peak peak, Peak second)
        => second.Score <= 0 ? double.PositiveInfinity : peak.Score / second.Score;

    private bool Rejected(Peak peak, double ratio, double confidence)
        => peak.Score < _options.MinScore || ratio < _options.AmbiguityRatio || confidence < _options.MinConfidence;

    private LocatorResult Record(LocatorResult result, Stopwatch watch, bool count = true)
    {
        var elapsed = result.ElapsedMs > 0 ? result.ElapsedMs : watch.Elapsed.TotalMilliseconds;
        if (count)
        {
            if (result.Ok) Stats.Succeeded++; else Stats.Failed++;
        }

        Stats.TotalElapsedMs += elapsed;
        if (elapsed > Stats.MaxElapsedMs) Stats.MaxElapsedMs = elapsed;
        if (!result.Ok) Stats.LastReason = LocatorReasons.Base(result.Reason);
        return result.ElapsedMs > 0 ? result : result with { ElapsedMs = elapsed };
    }

    private double Confidence(double score, double ratio)
    {
        var span = Math.Max(1e-6, 0.95 - _options.MinScore);
        var baseConfidence = Math.Clamp((score - _options.MinScore) / span, 0, 1);
        if (double.IsPositiveInfinity(ratio)) return baseConfidence;
        var penalty = Math.Clamp((ratio - 1.0) / Math.Max(1e-6, _options.AmbiguityRatio - 1.0), 0, 1);
        return baseConfidence * penalty;
    }

}
