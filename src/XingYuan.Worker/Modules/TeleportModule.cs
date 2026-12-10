using System.Globalization;
using System.Text.Json.Nodes;
using XingYuan.Core;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Maps;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

namespace XingYuan.Worker.Modules;

/// <summary>
/// 传送全流程（1-7）模块。这是系统里唯一一条“不可逆”的任务：
/// 声明 <c>HasIrreversibleSteps</c> 且 <c>NotResumable</c>，于是失败后不会被自动重跑、
/// 也不会从半路续跑——重试必须由人重新发起一次。
/// </summary>
internal sealed partial class TeleportModule : ITaskModule
{
    public const string TaskId = "teleport.go";

    public string Id => TaskId;

    public string Name => "传送到点";

    public TaskCategory Category => TaskCategory.OneTime;

    public ResumePolicy Resume => ResumePolicy.NotResumable;

    public TaskGraph Build(TaskContext ctx, JsonNode? args)
    {
        var parsed = TeleportArgs.Parse(args);
        return new TaskGraph(
            Id,
            Name,
            Category,
            new SequenceNode("root", new TaskNode[]
            {
                new ActionNode("teleport.job", (c, ct) => RunAsync(c, parsed, ct), MaxAttempts: 1, Timeout: parsed.Timeout),
            }),
            new TaskOptions
            {
                // 不可逆：确认点下去之后世界可能已经换了，自动重试等于把玩家传到别处。
                HasIrreversibleSteps = true,
                Resume = ResumePolicy.NotResumable,
                DefaultStepTimeout = parsed.Timeout,
            });
    }

    private static Task<ActionResult> RunAsync(TaskContext ctx, TeleportArgs args, CancellationToken ct)
    {
        if (!args.Valid) return Task.FromResult(ActionResult.Fail($"{TeleportReasons.ConfigInvalid}:{args.Error}"));

        SceneAnchorSet? anchors;
        try
        {
            anchors = SceneAnchorSet.Load(args.AnchorsPath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Task.FromResult(ActionResult.Fail(TeleportReasons.AnchorsMissingOf(TeleportMapView.TitleAnchor)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            return Task.FromResult(ActionResult.Fail(
                $"{TeleportReasons.AnchorsMissing}:{TeleportMapView.TitleAnchor}:{ex.GetType().Name}"));
        }

        if (!TeleportMapView.TryCreate(anchors, out var view, out var viewReason) || view is null)
        {
            return Task.FromResult(ActionResult.Fail(viewReason));
        }

        if (!TeleportTemplateSet.TryLoad(args.TemplatesPath, out var templates, out var templateReason) || templates is null)
        {
            return Task.FromResult(ActionResult.Fail(templateReason));
        }

        MapPackage package;
        try
        {
            package = args.MapPath is { } path
                ? MapPackage.Parse(File.ReadAllText(path), path)
                // 按 mapId 从同一份已发布清单里选图并校验产物：正式包只有 worker/data/map 这一份，
                // 开发态落到 data/map/import，界面与诊断包读的也是同一个目录。
                : MapImporter.LoadPublished(MapRoots.Resolve(AppContext.BaseDirectory), args.Options.MapId);
            if (args.MapPath is { } explicitPath && Drift(package, explicitPath) is { } drift)
                return Task.FromResult(ActionResult.Fail(TeleportReasons.PackageDriftOf(drift)));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Task.FromResult(ActionResult.Fail($"{TeleportReasons.PackageMissing}:{args.MapPath}"));
        }
        catch (Exception ex) when (ex is MapSourceException or FormatException or System.Text.Json.JsonException
            or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return Task.FromResult(ActionResult.Fail(TeleportReasons.PackageDriftOf(args.MapPath ?? args.Options.MapId)));
        }

        var options = args.Options with { MapId = package.MapId };

        var nodes = new MapPackageNodeSource(package);
        if (templates.Synthetic)
        {
            return Task.FromResult(ActionResult.Fail($"{TeleportReasons.TemplatesInvalid}:synthetic"));
        }

        var surface = new ContextTeleportSurface(ctx, ct);
        var job = new TeleportJob(options, view, templates, nodes, args.Target, surface);
        var report = job.Run();

        ctx.Log.Info(
            $"teleport {(report.Ok ? "ok" : "fail")} target={args.Target} stage={report.StageName} reason={report.Reason} " +
            $"pans={report.Pans} scans={report.Scans} confirms={report.Confirms} icons={report.Icons} " +
            $"residual={report.ResidualMeters:F2}m arrival={report.ArrivalMeters:F2}m verified={report.ArrivalVerified}");

        return Task.FromResult(report.Ok
            ? new ActionResult(true, report.Reason)
            : ActionResult.Fail(report.Reason));
    }

}

/// <summary>
/// 把 <see cref="TaskContext"/> 接到 <see cref="ITeleportSurface"/> 上。所有闸门（暂停、中断、守门、租约）都在这儿收口，
/// Core 那边看不见线程与真机。
/// </summary>
internal sealed class ContextTeleportSurface(TaskContext ctx, CancellationToken ct) : ITeleportSurface
{
    public SceneId Scene => ctx.Observation?.Scene ?? SceneId.Unknown;

    public bool Stable => ctx.Observation?.Stable == true;

    public bool TryGetFrame(out FrameLease lease, out long nowTicks)
    {
        nowTicks = Clock.NowTicks();
        var frame = ctx.TryFrame();
        if (frame is null)
        {
            lease = default;
            return false;
        }

        // FrameContext 只是租约的包装；租约本身由 job 负责释放，这里不再二次释放。
        lease = frame.Lease;
        return true;
    }

    public bool ClickFramePixel(FrameMeta expected, double px, double py) => ctx.ClickFramePixel(expected, px, py, ct);

    public bool DragFramePixel(FrameMeta expected, double x1, double y1, double x2, double y2, int steps, int stepDelayMs) =>
        ctx.DragFramePixel(expected, x1, y1, x2, y2, steps, stepDelayMs, ct);

    public bool KeyPress(int virtualKey)
    {
        ct.ThrowIfCancellationRequested();
        return !ctx.Pause.IsPaused && ctx.Interruption?.IsClosed != true && ctx.KeyPress(virtualKey);
    }

    public bool TryPosition(out PositionSnapshot snapshot) => ctx.TryPosition(out snapshot);

    public void Record(string step, string? detail)
    {
        ctx.Log.Info(string.IsNullOrEmpty(detail) ? $"teleport {step}" : $"teleport {step} {detail}");
        if (step is TeleportJob.StepConfirm or TeleportJob.StepArrive or TeleportJob.StepUnverified or TeleportJob.StepFail)
        {
            // 不可逆动作必须“点完立刻记账”：崩在下一行也不能让台账以为还没确认过。
            ctx.Checkpoint(step, detail);
        }
    }

    public void Wait(int milliseconds)
    {
        ct.ThrowIfCancellationRequested();
        if (ctx.Interruption is { IsClosed: true }) throw new OperationCanceledException("interrupted");
        if (milliseconds > 0 && ct.WaitHandle.WaitOne(milliseconds)) ct.ThrowIfCancellationRequested();
    }
}

/// <summary>任务参数。缺 <c>target</c> 直接判配置错——没有目标的传送任务等于随机传送。</summary>
internal sealed record TeleportArgs
{
    public string Target { get; init; } = string.Empty;

    public TeleportOptions Options { get; init; } = TeleportOptions.Default;

    public string TemplatesPath { get; init; } = Path.Combine(AppContext.BaseDirectory, TeleportTemplateSet.DefaultFileName);

    public string AnchorsPath { get; init; } = Path.Combine(AppContext.BaseDirectory, "anchors.json");

    public string? MapPath { get; init; }

    public TimeSpan Timeout => TimeSpan.FromMilliseconds(Options.TimeoutMs);

    public bool Valid => Error.Length == 0;

    public string Error { get; init; } = string.Empty;

    public static TeleportArgs Parse(JsonNode? args)
    {
        var node = args as JsonObject;
        var target = node?["target"]?.GetValue<string>() ?? node?["teleportId"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(target)) return new TeleportArgs { Error = "target" };

        var mapId = node?["mapId"]?.GetValue<string>() ?? TeleportOptions.Default.MapId;
        var templates = node?["templates"]?.GetValue<string>()
            ?? Path.Combine(AppContext.BaseDirectory, TeleportTemplateSet.DefaultFileName);
        var anchors = node?["anchors"]?.GetValue<string>() ?? Path.Combine(AppContext.BaseDirectory, "anchors.json");
        var mapPath = node?["mapPath"]?.GetValue<string>();

        var options = TeleportOptions.Default with
        {
            MapId = mapId,
            OpenMap = node?["openMap"]?.GetValue<bool>() ?? false,
            MaxPans = Int(node, "maxPans") ?? TeleportOptions.Default.MaxPans,
            PanStepPx = Int(node, "panStepPx") ?? TeleportOptions.Default.PanStepPx,
            ScanStepX = Int(node, "scanStepX") ?? TeleportOptions.Default.ScanStepX,
            ScanStepY = Int(node, "scanStepY") ?? TeleportOptions.Default.ScanStepY,
            ScanTimeoutMs = Int(node, "scanTimeoutMs") ?? TeleportOptions.Default.ScanTimeoutMs,
            PanSettleMs = Int(node, "panSettleMs") ?? TeleportOptions.Default.PanSettleMs,
            ConfirmTimeoutMs = Int(node, "confirmTimeoutMs") ?? TeleportOptions.Default.ConfirmTimeoutMs,
            ArrivalSettleMs = Int(node, "arrivalSettleMs") ?? TeleportOptions.Default.ArrivalSettleMs,
            TimeoutMs = Int(node, "timeoutMs") ?? TeleportOptions.Default.TimeoutMs,
            ArrivalToleranceM = Double(node, "arrivalToleranceM") ?? TeleportOptions.Default.ArrivalToleranceM,
        };

        if (!TeleportOptions.TryParseNodePolicy(node?["nodePolicy"]?.GetValue<string>(), out var policy) || policy == NodePolicy.First)
        {
            return new TeleportArgs { Error = "nodePolicy" };
        }

        return new TeleportArgs
        {
            Target = target,
            Options = options with { NodePolicy = policy },
            TemplatesPath = templates,
            AnchorsPath = anchors,
            MapPath = mapPath,
        };
    }

    private static int? Int(JsonObject? node, string name)
    {
        if (node?[name] is not JsonNode value) return null;
        try
        {
            return value.GetValue<int>();
        }
        catch (FormatException)
        {
            return Convert.ToInt32(value.GetValue<double>(), CultureInfo.InvariantCulture);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static double? Double(JsonObject? node, string name)
    {
        if (node?[name] is not JsonNode value) return null;
        try
        {
            return value.GetValue<double>();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
