using System.Globalization;
using XingYuan.Core.Vision;

namespace XingYuan.Core.Tasks;

/// <summary>
/// 传送全流程的失败原因字面量。日志、台账、IPC 错误、断言、UI 文案都读这几串，
/// 改名等于改协议；带参数的原因一律用 <c>基名:细节</c>，<see cref="Base"/> 取基名做聚合。
/// </summary>
public static class TeleportReasons
{
    public const string MapNotOpen = "map-not-open";
    public const string MapViewUnexpected = "map-view-unexpected";
    public const string AnchorsMissing = "teleport-anchors-missing";
    public const string TemplatesMissing = TeleportReasonsOf.TemplatesMissing;
    public const string TemplatesUnreadable = TeleportReasonsOf.TemplatesUnreadable;
    public const string TemplatesInvalid = TeleportReasonsOf.TemplatesInvalid;
    public const string PackageMissing = "map-package-missing";
    public const string PackageDrift = "map-package-drift";
    public const string NodeInvalid = "node-invalid";
    public const string ScanGridInvalid = TeleportScanLimits.ScanGridInvalid;
    public const string ScanTimeout = TeleportScanLimits.ScanTimeout;
    public const string CalibrationInsufficient = "calibration-insufficient-anchors";
    public const string CalibrationResidual = "calibration-residual-too-high";
    public const string CalibrationDegenerate = "calibration-degenerate";
    public const string TargetNotInView = "target-not-in-view";
    public const string NodeNotFound = "node-not-found";
    public const string NodeAmbiguous = "node-ambiguous";
    public const string ConfirmPanelMissing = "confirm-panel-missing";
    public const string ConfirmNoEffect = "confirm-no-effect";
    public const string ArrivalUnconfirmed = "arrival-unconfirmed";
    public const string ArrivalMismatch = "arrival-mismatch";
    public const string ArrivalUnverified = "arrival-unverified";
    public const string NoFrame = "no-frame";
    public const string Timeout = "timeout";
    public const string ConfigInvalid = "config-invalid";
    public const string NodePolicyFirst = "node-policy-first";
    public const string Arrived = "arrived";

    public static string AnchorsMissingOf(string name) => $"{AnchorsMissing}:{name}";

    public static string PackageDriftOf(string code) => $"{PackageDrift}:{code}";

    public static string NodeInvalidOf(string id) => $"{NodeInvalid}:{id}";

    public static string ArrivalMismatchOf(double meters) =>
        $"{ArrivalMismatch}:{meters.ToString("0.##", CultureInfo.InvariantCulture)}";

    /// <summary>取基名：<c>arrival-mismatch:12.3</c> → <c>arrival-mismatch</c>。</summary>
    public static string Base(string reason)
    {
        if (string.IsNullOrEmpty(reason)) return reason;
        var i = reason.IndexOf(':');
        return i < 0 ? reason : reason[..i];
    }

    /// <summary>取细节：<c>node-invalid:tp_013</c> → <c>tp_013</c>；没有细节时给空串。</summary>
    public static string Detail(string reason)
    {
        if (string.IsNullOrEmpty(reason)) return string.Empty;
        var i = reason.IndexOf(':');
        return i < 0 ? string.Empty : reason[(i + 1)..];
    }
}

/// <summary>传送流程的状态机阶段。顺序即生命周期，<see cref="Done"/>/<see cref="Failed"/> 是终态。</summary>
public enum TeleportStage
{
    EnterMap = 0,
    EnsureMapView = 1,
    Calibrate = 2,
    Locate = 3,
    Pan = 4,
    Select = 5,
    Confirm = 6,
    WaitLoading = 7,
    Verify = 8,
    Done = 9,
    Failed = 10,
}

public static class TeleportStageName
{
    public static string Of(TeleportStage stage) => stage switch
    {
        TeleportStage.EnterMap => "enter-map",
        TeleportStage.EnsureMapView => "ensure-map-view",
        TeleportStage.Calibrate => "calibrate",
        TeleportStage.Locate => "locate",
        TeleportStage.Pan => "pan",
        TeleportStage.Select => "select",
        TeleportStage.Confirm => "confirm",
        TeleportStage.WaitLoading => "wait-loading",
        TeleportStage.Verify => "verify",
        TeleportStage.Done => "done",
        _ => "failed",
    };

    public static bool IsTerminal(TeleportStage stage) => stage is TeleportStage.Done or TeleportStage.Failed;
}

/// <summary>选点策略：先用相机内参（标定）还是先用图标相对关系（扫描）。</summary>
public enum NodePolicy
{
    /// <summary>标定优先：用相机内参把它换算成坐标，再投影目标（默认）。</summary>
    Calibrated = 0,

    /// <summary>扫描优先：只认扫描到的图标相对关系，不依赖内参。</summary>
    Scan = 1,

    /// <summary>首个可见：只用来跑通流程，结果不可信时会如实报 <c>node-policy-first</c>。</summary>
    First = 2,
}

/// <summary>传送流程的硬边界。这里每一条都不可由任务参数放宽，只能调得更保守。</summary>
public static class TeleportLimits
{
    /// <summary>确认按钮最多点一次。传送不可逆，重试一次就是多传一次（不变式 1）。</summary>
    public const int MaxConfirms = 1;

    public const int MinMaxPans = 0;
    public const int MaxMaxPans = 8;

    public const int MinPanStepPx = 300;
    public const int MaxPanStepPx = 800;

    public const int MinScanStep = 16;
    public const int MaxScanStep = 96;

    public const int MinTimeoutMs = 5_000;
    public const int MaxTimeoutMs = 180_000;

    public const double MinArrivalToleranceM = 1;
    public const double MaxArrivalToleranceM = 50;

    public const int MinScanTimeoutMs = 50;
    public const int MaxScanTimeoutMs = 2_000;

    public const int MinPanSettleMs = 60;
    public const int MaxPanSettleMs = 2_000;

    public const int MinConfirmTimeoutMs = 300;
    public const int MaxConfirmTimeoutMs = 10_000;

    public const int MinArrivalSettleMs = 100;
    public const int MaxArrivalSettleMs = 5_000;

    public const double MinScanScore = 0.60;
    public const double MaxScanScore = 0.99;
}

/// <summary>虚拟键码。只放流程真正用到的那几个，多的留到用得上再加。</summary>
public static class TeleportKeys
{
    public const int M = 0x4D;
    public const int Escape = 0x1B;
}

/// <summary>
/// 传送任务参数。全部有默认值，配置越界在 <see cref="Clamp"/> 里记一条可读的钳制说明，
/// 绝不让一个手误的值（比如 maxPans=99）变成任务里的 99 次拖拽。
/// </summary>
public sealed record TeleportOptions
{
    public static TeleportOptions Default { get; } = new();

    /// <summary>是否由任务自己开地图。默认否——玩家已经开着地图时不该再按一次。</summary>
    public bool OpenMap { get; init; }

    public int OpenMapKey { get; init; } = TeleportKeys.M;

    public NodePolicy NodePolicy { get; init; } = NodePolicy.Calibrated;

    public int MaxPans { get; init; } = 4;

    public int PanStepPx { get; init; } = 360;

    public int ScanStepX { get; init; } = 35;

    public int ScanStepY { get; init; } = 45;

    public double ScanMinScore { get; init; } = 0.82;

    public int ScanTimeoutMs { get; init; } = TeleportScanLimits.DefaultBudgetMs;

    public int PanSettleMs { get; init; } = 220;

    public int ConfirmTimeoutMs { get; init; } = 1_500;

    public int ArrivalSettleMs { get; init; } = 400;

    public double ArrivalToleranceM { get; init; } = 8;

    public int TimeoutMs { get; init; } = 120_000;

    public string MapId { get; init; } = "starter-plain";

    /// <summary>
    /// 钳制到合法区间，返回被改过的项（形如 <c>maxPans=99→8</c>）。调用方必须把它写进日志：
    /// 一个被静默钳掉的参数，等于把配置错误藏进了行为差异里。
    /// </summary>
    public TeleportOptions Clamp(out IReadOnlyList<string> notes)
    {
        var changed = new List<string>();

        var maxPans = ClampInt("maxPans", MaxPans, TeleportLimits.MinMaxPans, TeleportLimits.MaxMaxPans, changed);
        var panStep = ClampInt("panStepPx", PanStepPx, TeleportLimits.MinPanStepPx, TeleportLimits.MaxPanStepPx, changed);
        var scanStepX = ClampInt("scanStepX", ScanStepX, TeleportLimits.MinScanStep, TeleportLimits.MaxScanStep, changed);
        var scanStepY = ClampInt("scanStepY", ScanStepY, TeleportLimits.MinScanStep, TeleportLimits.MaxScanStep, changed);
        var scanTimeout = ClampInt("scanTimeoutMs", ScanTimeoutMs, TeleportLimits.MinScanTimeoutMs, TeleportLimits.MaxScanTimeoutMs, changed);
        var panSettle = ClampInt("panSettleMs", PanSettleMs, TeleportLimits.MinPanSettleMs, TeleportLimits.MaxPanSettleMs, changed);
        var confirmTimeout = ClampInt("confirmTimeoutMs", ConfirmTimeoutMs, TeleportLimits.MinConfirmTimeoutMs, TeleportLimits.MaxConfirmTimeoutMs, changed);
        var arrivalSettle = ClampInt("arrivalSettleMs", ArrivalSettleMs, TeleportLimits.MinArrivalSettleMs, TeleportLimits.MaxArrivalSettleMs, changed);
        var timeout = ClampInt("timeoutMs", TimeoutMs, TeleportLimits.MinTimeoutMs, TeleportLimits.MaxTimeoutMs, changed);
        var tolerance = ArrivalToleranceM;
        if (tolerance < TeleportLimits.MinArrivalToleranceM || tolerance > TeleportLimits.MaxArrivalToleranceM)
        {
            var clamped = Math.Clamp(tolerance, TeleportLimits.MinArrivalToleranceM, TeleportLimits.MaxArrivalToleranceM);
            changed.Add($"arrivalToleranceM={tolerance:0.##}→{clamped:0.##}");
            tolerance = clamped;
        }

        var score = ScanMinScore;
        if (score < TeleportLimits.MinScanScore || score > TeleportLimits.MaxScanScore)
        {
            var clamped = Math.Clamp(score, TeleportLimits.MinScanScore, TeleportLimits.MaxScanScore);
            changed.Add($"scanMinScore={score:0.###}→{clamped:0.###}");
            score = clamped;
        }

        notes = changed;
        return this with
        {
            MaxPans = maxPans,
            PanStepPx = panStep,
            ScanStepX = scanStepX,
            ScanStepY = scanStepY,
            ScanTimeoutMs = scanTimeout,
            PanSettleMs = panSettle,
            ConfirmTimeoutMs = confirmTimeout,
            ArrivalSettleMs = arrivalSettle,
            TimeoutMs = timeout,
            ArrivalToleranceM = tolerance,
            ScanMinScore = score,
        };
    }

    public static bool TryParseNodePolicy(string? text, out NodePolicy policy)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case null or "":
            case "calibrated":
                policy = NodePolicy.Calibrated;
                return true;
            case "scan":
                policy = NodePolicy.Scan;
                return true;
            case "first":
                policy = NodePolicy.First;
                return true;
            default:
                policy = NodePolicy.Calibrated;
                return false;
        }
    }

    private static int ClampInt(string name, int value, int min, int max, List<string> changed)
    {
        if (value >= min && value <= max) return value;
        var clamped = Math.Clamp(value, min, max);
        changed.Add($"{name}={value}→{clamped}");
        return clamped;
    }
}
