using XingYuan.Core.Exploration;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Vision;

namespace XingYuan.Core.Tasks;

/// <summary>
/// 三种采集活动的共用流程只有一件事不同：屏幕上那一行长什么样。
/// 采集 / 挖矿 / 砍树不各写一套环，否则“进度超时”“产出没确认”迟早出现三份口径。
/// </summary>
public enum GatherActivity
{
    /// <summary>采集（花草/药材）。</summary>
    Collect = 0,

    /// <summary>挖矿。</summary>
    Mine = 1,

    /// <summary>砍树。</summary>
    Chop = 2,
}

public static class GatherActivities
{
    /// <summary>
    /// 每类活动在交互条带上对应的模板 id。改这里等于改协议：模板文件里必须有同名模板，
    /// 否则任务只会明确报 target-missing，不会误点别的行。
    /// </summary>
    public const string CollectTemplate = "gather.herb";

    public const string MineTemplate = "gather.ore";

    public const string ChopTemplate = "gather.wood";

    public static string DefaultTemplateId(GatherActivity activity) => activity switch
    {
        GatherActivity.Collect => CollectTemplate,
        GatherActivity.Mine => MineTemplate,
        GatherActivity.Chop => ChopTemplate,
        _ => throw new ArgumentOutOfRangeException(nameof(activity), activity, "未知采集活动"),
    };

    public static string Describe(GatherActivity activity) => activity switch
    {
        GatherActivity.Collect => "采集",
        GatherActivity.Mine => "挖矿",
        GatherActivity.Chop => "砍树",
        _ => activity.ToString(),
    };

    /// <summary>命令/参数里的活动名：只认英文小写与中文全称，拼错返回 false（调用方要明确报错，不默默按采集跑）。</summary>
    public static bool TryParse(string? text, out GatherActivity activity)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case null:
            case "":
                activity = GatherActivity.Collect;
                return false;
            case "collect":
            case "gather":
            case "采集":
                activity = GatherActivity.Collect;
                return true;
            case "mine":
            case "mining":
            case "挖矿":
                activity = GatherActivity.Mine;
                return true;
            case "chop":
            case "wood":
            case "logging":
            case "砍树":
                activity = GatherActivity.Chop;
                return true;
            default:
                activity = GatherActivity.Collect;
                return false;
        }
    }
}

/// <summary>
/// 采集/挖矿/砍树的可达半径。数字不写在这里：唯一来源是 2-8 的 <see cref="CoverageOptions.WalkingRadius"/> /
/// <see cref="CoverageOptions.RidingRadius"/>（步行 35 米 / 骑行 100 米）。两处各写一份数字，日后调一处
/// 就会变成“覆盖率算得进去、采集说太远”这种自相矛盾——半径口径只有一处，谁改都改它。
/// </summary>
public static class GatherRadius
{
    public static double WalkMeters => CoverageOptions.Default.WalkingRadius;

    public static double MountMeters => CoverageOptions.Default.RidingRadius;

    public static CoverageMode ModeOf(bool mounted) => mounted ? CoverageMode.Riding : CoverageMode.Walking;

    public static double For(bool mounted) => CoverageOptions.Default.Radius(ModeOf(mounted));
}

/// <summary>采集环的理由字面量。日志、台账、断言都读这几串，改名等于改协议。</summary>
public static class GatherReasons
{
    /// <summary>没有可去的采集点（参数里没给点位 / 地图数据里没有该类点位）。</summary>
    public const string TargetMissing = "target-missing";

    /// <summary>点位超出步行/骑行半径：到不了，别让它一边走一边超时。</summary>
    public const string OutOfRange = "out-of-range";

    /// <summary>到位了但交互行不在（被采掉了/切屏了/换了一条列表）。</summary>
    public const string InteractionMissing = "interaction-missing";

    /// <summary>交互之后作业进度一直走不完。</summary>
    public const string ProgressTimeout = "progress-timeout";

    /// <summary>定位不可用。本批补充原因：没有坐标时“距离”这一栏是假的，不能拿它判 out-of-range。</summary>
    public const string PositionUnavailable = "position-unavailable";

    public const string Approach = "approach";
    public const string Interact = "interact";
    public const string ProgressRunning = "progress-running";
    public const string ProgressStalled = "progress-stalled";
    public const string WaitingConfirm = "waiting-confirm";
    public const string Done = "done";
}

/// <summary>一个可去的采集点：地图/录制数据给出的世界坐标。屏幕上那一行是什么由活动决定（<see cref="GatherOptions.TemplateId"/>）。</summary>
public readonly record struct GatherTarget(string Id, Vec2 Position);

public sealed record GatherOptions(GatherActivity Activity)
{
    /// <summary>条带上的目标模板；不给就按活动取默认（见 <see cref="GatherActivities.DefaultTemplateId"/>）。</summary>
    public string TemplateId { get; init; } = GatherActivities.DefaultTemplateId(Activity);

    public InteractionBand Band { get; init; } = InteractionBand.Default;

    /// <summary>骑行时按 100 米算可达，步行 35 米。</summary>
    public bool Mounted { get; init; }

    /// <summary>进这个距离才算“到位、可以按交互”。比可达半径小得多：隔着 20 米点列表是点不到的。</summary>
    public double InteractRangeMeters { get; init; } = 3.0;

    /// <summary>作业进度上限（毫秒）。超了还没走完就是 <c>progress-timeout</c>，不无限等。</summary>
    public double ProgressTimeoutMs { get; init; } = 8000;

    /// <summary>产出确认窗口（毫秒）：交互行消失后多久还没见到掉落，就记 Unconfirmed。</summary>
    public double ConfirmTimeoutMs { get; init; } = 1500;

    /// <summary>
    /// 交互生效的判定余量（毫秒）：点击到画面更新有 DWM 一到两帧延迟，
    /// 提前判“画面没变”会把每次都记成没生效（1-4 深审 M3 同样的坑）。
    /// </summary>
    public double ConfirmSettleMs { get; init; } = 50;

    /// <summary>作业进度的观测窗（参考 1920×1080 系）。不做 OCR：只认这块区域的像素差分。</summary>
    public RectI ProgressRoi { get; init; } = new(760, 986, 400, 24);

    /// <summary>模板匹配阈值；不给就用模板集自带的阈值（默认 0.82）。</summary>
    public double? MinScore { get; init; }

    public double RadiusMeters => GatherRadius.For(Mounted);
}

public enum GatherStage
{
    /// <summary>还没拿到目标。</summary>
    Locate = 0,

    /// <summary>在可达半径内、但还没进交互距离：只发“往哪走”的意图。</summary>
    Approach = 1,

    /// <summary>到位且有交互行：这一帧该按交互。</summary>
    Interact = 2,

    /// <summary>交互已按下，正在读作业进度。</summary>
    Progress = 3,

    /// <summary>交互行消失（作业完成），正在确认产出。</summary>
    Confirm = 4,

    /// <summary>产出确认到位，成功。</summary>
    Done = 5,

    /// <summary>失败（<see cref="GatherTick.Failure"/> 给原因）。</summary>
    Failed = 6,
}

public readonly record struct GatherTick(
    GatherStage Stage,
    string Reason,
    string? Failure,
    InteractionCandidate? Target,
    Vec2? ApproachTo,
    double DistanceMeters,
    int ProgressChanges)
{
    /// <summary>这一帧该按交互（点交互行中心）。其余一律不动输入。</summary>
    public bool ShouldInteract => Stage == GatherStage.Interact;

    public bool Finished => Stage is GatherStage.Done or GatherStage.Failed;

    /// <summary>只有“作业进度走完 + 产出确认”才算成功；Unconfirmed 永远不会走到这里。</summary>
    public bool Succeeded => Stage == GatherStage.Done && Failure is null;
}

/// <summary>
/// 采集 / 挖矿 / 砍树共用的作业环：喂一帧 + 当前位置 + 当前时刻，返回这一帧该做什么。
///
/// <para>
/// 为什么放 Core：这条环是本批全部业务判据（找交互行、作业进度、产出确认、失败原因），
/// 只有能拿合成帧 + 合成坐标推它，才可能在没有游戏窗口的情况下把“没产出不算成功”这条守住。
/// </para>
///
/// <para>
/// 口径照抄 1-4 的拾取确认，不另造一套：交互行消失或掉落图标变多才算产出确认，
/// 什么都看不到记 <c>confirm-failed</c>（Unconfirmed），绝不把“没看见”当成“成功”。
/// 空场景同样按 Unconfirmed 处理——屏上一行都没有时不存在“产出变多了”的证据。
/// </para>
///
/// <para>走到点位不发输入：移动交给路线执行器/纯追踪，本环只输出 <see cref="GatherTick.ApproachTo"/> 这个意图。</para>
/// </summary>
public sealed class GatherJob
{
    private readonly InteractTemplateSet _templates;
    private readonly GatherOptions _options;
    private readonly GatherTarget? _target;
    private readonly double _minScore;

    private GatherStage _stage = GatherStage.Locate;
    private string _reason = GatherReasons.TargetMissing;
    private string? _failure;
    private InteractionCandidate? _row;
    private Vec2? _approachTo;
    private GatherTick _last = new(GatherStage.Locate, GatherReasons.TargetMissing, null, null, null, 0, 0);

    private bool _interacted;
    private long _interactedAt;
    private long _confirmStartedAt;
    private int _lootBefore;
    private long _interactSignature;
    private long _signature;
    private long _lastSignature;
    private int _progressChanges;
    private double _distance;

    public GatherJob(InteractTemplateSet templates, GatherTarget? target, GatherOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(templates);
        if (templates.Count == 0) throw new ArgumentException("模板集为空，采集环没有意义", nameof(templates));
        _templates = templates;
        _options = options ?? new GatherOptions(GatherActivity.Collect);
        if (!_options.Band.IsValid) throw new ArgumentException($"条带非法：{_options.Band}", nameof(options));
        _target = target;
        _minScore = Math.Clamp(
            _options.MinScore ?? templates.Threshold,
            InteractTemplateSet.MinThreshold,
            InteractTemplateSet.MaxThreshold);
    }

    public GatherOptions Options => _options;

    public GatherStage Stage => _stage;

    public string Reason => _reason;

    /// <summary>失败原因；成功或进行中为 null。</summary>
    public string? Failure => _failure;

    public bool Finished => _stage is GatherStage.Done or GatherStage.Failed;

    public bool Succeeded => _stage == GatherStage.Done && _failure is null;

    /// <summary>按下交互的次数（一次采集只按一次；按不出去由调用方决定重试）。</summary>
    public int Interacts { get; private set; }

    /// <summary>产出确认成立的次数。</summary>
    public int Confirmed { get; private set; }

    /// <summary>产出没确认的次数（1-4 口径的 Unconfirmed，不算成功）。</summary>
    public int Unconfirmed { get; private set; }

    /// <summary>作业进度窗口里读到过几次像素变化（“进度在走”的客观证据）。</summary>
    public int ProgressChanges => _progressChanges;

    public string Summary =>
        $"activity={_options.Activity} template={_options.TemplateId} interacts={Interacts} " +
        $"confirmed={Confirmed} unconfirmed={Unconfirmed} progress={_progressChanges} " +
        $"distance={_distance:F1}m radius={_options.RadiusMeters:F0}m reason={_reason}";

    /// <summary>推进一帧。调用方循环到 <see cref="Finished"/> 为 true。</summary>
    public GatherTick Tick(FrameBuffer frame, Vec2 position, long nowTicks)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (Finished) return _last;

        // 没有可去的点位：屏幕上有交互行也不猜它对应哪个点——采集点由数据指派，猜出来的点没法回收拾。
        if (_target is not { } target) return Fail(GatherReasons.TargetMissing, nowTicks);

        _distance = Vec2.Distance(position, target.Position);
        var candidates = _templates.Scan(frame, _options.Band);
        _row = RowFor(candidates, _options.TemplateId);
        _signature = Signature(frame, _options.ProgressRoi);

        // 作业进度只认“这块区域变过没有”：交互之后每变一次记一次，日志能看出进度是在走还是卡着。
        if (_signature != _lastSignature)
        {
            _lastSignature = _signature;
            if (_interacted) _progressChanges++;
        }

        if (!_interacted) return BeforeInteract(nowTicks, target, candidates);

        return AfterInteract(nowTicks, candidates);
    }

    private GatherTick BeforeInteract(long nowTicks, GatherTarget target, IReadOnlyList<InteractionCandidate> candidates)
    {
        // 半径口径：走不过去的点当场报 out-of-range，不要“一边走一边超时”。
        if (_distance > _options.RadiusMeters) return Fail(GatherReasons.OutOfRange, nowTicks);

        // 还没进交互距离：只发意图（往目标点走），移动本身由路线执行器/纯追踪做。
        if (_distance > _options.InteractRangeMeters)
        {
            _stage = GatherStage.Approach;
            _approachTo = target.Position;
            return Result(GatherStage.Approach, GatherReasons.Approach, nowTicks);
        }

        // 到位了却没有交互行：这条列表已经不是我们看见的那条，别对着空列表按。
        if (_row is not { } row) return Fail(GatherReasons.InteractionMissing, nowTicks);

        _interacted = true;
        _interactedAt = nowTicks;
        _interactSignature = _signature;
        _lootBefore = CountLoot(candidates);
        Interacts++;
        _stage = GatherStage.Interact;
        _approachTo = null;
        return Result(GatherStage.Interact, GatherReasons.Interact, nowTicks, row);
    }

    private GatherTick AfterInteract(long nowTicks, IReadOnlyList<InteractionCandidate> candidates)
    {
        var loot = CountLoot(candidates);

        // 产出确认的第一档证据：掉落图标变多（1-4 的 loot-grew），见到就算数。
        if (loot > _lootBefore) return MarkConfirmed(nowTicks);

        if (_row is not { } row)
        {
            // 交互行消失 = 作业进度走完，进入产出确认窗口（空场景在这里就是 Unconfirmed）。
            if (_stage != GatherStage.Confirm)
            {
                _stage = GatherStage.Confirm;
                _confirmStartedAt = nowTicks;
            }

            // 整块画面没有任何过阈值的行（空场景/纯黑/换了界面）：没有“产出变多”的证据，
            // 当场按 Unconfirmed 收工，不白等满窗口。注意不能写成 candidates.Count == 0：
            // 扫描对每一行都会给出最高分模板（黑屏时是 0 分），要按“过阈值”判“有证据”。
            if (!AnyEvidence(candidates)) return MarkUnconfirmed(nowTicks);
            if (AgeMs(nowTicks, _confirmStartedAt) >= _options.ConfirmTimeoutMs) return MarkUnconfirmed(nowTicks);

            return Result(GatherStage.Confirm, GatherReasons.WaitingConfirm, nowTicks);
        }

        // 交互行还在：画面一点没变就是“交互没生效”（1-4 的 confirm-failed 口径），不是“还在采”。
        var unchanged = _signature == _interactSignature && loot == _lootBefore;
        if (unchanged)
        {
            if (AgeMs(nowTicks, _interactedAt) >= _options.ConfirmSettleMs) return MarkUnconfirmed(nowTicks);

            _stage = GatherStage.Progress;
            return Result(GatherStage.Progress, GatherReasons.ProgressStalled, nowTicks, row);
        }

        // 画面在变（进度在走）但走不完：明确报进度超时，别无限等。
        if (AgeMs(nowTicks, _interactedAt) >= _options.ProgressTimeoutMs) return Fail(GatherReasons.ProgressTimeout, nowTicks);

        _stage = GatherStage.Progress;
        return Result(GatherStage.Progress, GatherReasons.ProgressRunning, nowTicks, row);
    }

    private GatherTick MarkConfirmed(long nowTicks)
    {
        Confirmed++;
        _failure = null;
        _stage = GatherStage.Done;
        _reason = PickupReasons.LootGrew;
        return Result(GatherStage.Done, _reason, nowTicks, _row);
    }

    private GatherTick MarkUnconfirmed(long nowTicks)
    {
        Unconfirmed++;
        _failure = PickupReasons.ConfirmFailed;
        _stage = GatherStage.Failed;
        _reason = PickupReasons.ConfirmFailed;
        return Result(GatherStage.Failed, _reason, nowTicks, _row);
    }

    private GatherTick Fail(string failure, long nowTicks)
    {
        _failure = failure;
        _stage = GatherStage.Failed;
        _reason = failure;
        return Result(GatherStage.Failed, failure, nowTicks);
    }

    private GatherTick Result(GatherStage stage, string reason, long nowTicks, InteractionCandidate? row = null)
    {
        _reason = reason;
        if (row is { } present) _row = present;
        _last = new GatherTick(stage, reason, _failure, _row, _approachTo, _distance, _progressChanges);
        return _last;
    }

    private InteractionCandidate? RowFor(IReadOnlyList<InteractionCandidate> candidates, string templateId)
    {
        InteractionCandidate? best = null;
        foreach (var candidate in candidates)
        {
            if (!string.Equals(candidate.TemplateId, templateId, StringComparison.Ordinal)) continue;
            if (candidate.Score < _minScore) continue;
            if (best is null || candidate.Score > best.Value.Score) best = candidate;
        }

        return best;
    }

    private int CountLoot(IReadOnlyList<InteractionCandidate> candidates)
    {
        var count = 0;
        foreach (var candidate in candidates)
        {
            if (InteractTemplateSet.IsLootId(candidate.TemplateId) && candidate.Score >= _minScore) count++;
        }

        return count;
    }

    /// <summary>有没有“过阈值的行”。空场景/纯黑画面的扫描结果是每行 0 分，不能算证据。</summary>
    private bool AnyEvidence(IReadOnlyList<InteractionCandidate> candidates)
    {
        foreach (var candidate in candidates)
        {
            if (candidate.Score >= _minScore) return true;
        }

        return false;
    }

    /// <summary>
    /// 作业进度窗口的像素指纹：按 16×4 抽样求和，带横向位置权重。
    /// 不做 OCR（计划 §4 第 3 条）：进度只认“这块区域变了没有”。整块画面重绘但进度没动的情况
    /// 由“交互行是否消失”兜底，所以这里不需要更精细的判据。
    /// </summary>
    private static long Signature(FrameBuffer frame, RectI roi)
    {
        var meta = frame.Meta;
        if (meta.Width <= 0 || meta.Height <= 0 || roi.IsEmpty || meta.BytesPerPixel <= 0) return 0;

        var x0 = Math.Clamp((int)Math.Round(roi.X * meta.Width / (double)SceneAnchorSet.ReferenceWidth), 0, meta.Width - 1);
        var x1 = Math.Clamp((int)Math.Round((roi.X + roi.Width) * meta.Width / (double)SceneAnchorSet.ReferenceWidth), x0 + 1, meta.Width);
        var y0 = Math.Clamp((int)Math.Round(roi.Y * meta.Height / (double)SceneAnchorSet.ReferenceHeight), 0, meta.Height - 1);
        var y1 = Math.Clamp((int)Math.Round((roi.Y + roi.Height) * meta.Height / (double)SceneAnchorSet.ReferenceHeight), y0 + 1, meta.Height);

        long sum = 0;
        var bpp = meta.BytesPerPixel;
        var limit = frame.Pixels.Length;
        for (var y = y0; y < y1; y += 4)
        {
            var rowOffset = y * meta.Stride;
            for (var x = x0; x < x1; x += 16)
            {
                var offset = rowOffset + x * bpp;
                if (offset < 0 || offset >= limit) continue;
                sum += frame.Pixels[offset] * ((x - x0) / 16 + 1);
            }
        }

        return sum;
    }

    /// <summary>时刻差（毫秒）。0 表示“从未发生”，按 +∞ 处理：不把“没按过”算成“刚按过”。</summary>
    private static double AgeMs(long nowTicks, long sinceTicks) =>
        sinceTicks == 0 ? double.PositiveInfinity : Clock.TicksToMs(nowTicks - sinceTicks);
}
