using System.Globalization;
using System.Text.Json.Nodes;
using XingYuan.Core;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

namespace XingYuan.Worker.Modules;

/// <summary>
/// 采集 / 挖矿 / 砍树（<c>gather.job</c>）。三种活动共用一条流程，只是条带上的模板不同：
/// 找交互行 → 往点位走（只发意图，移动交给路线执行器/纯追踪）→ 按交互 → 读作业进度 → 产出确认。
/// 判断全在 <see cref="GatherJob"/> 里，模块只做「读参数 → 喂帧与坐标 → 落日志/台账」。
///
/// <para>
/// 参数（全部可选，<c>node</c> 是唯一有意义的必填项）：
/// <c>activity</c>（<c>collect</c>｜<c>mine</c>｜<c>chop</c>，也收中文）、<c>target</c> 模板 id、
/// <c>node</c> 采集点世界坐标 <c>"x,z"</c>、<c>nodeId</c>、<c>mounted</c>（骑行按 100 米算）、
/// <c>band</c>、<c>interactRange</c>、<c>progressTimeoutMs</c>、<c>confirmTimeoutMs</c>、
/// <c>minScore</c>、<c>templates</c>、<c>delayMs</c>、<c>noFrameTimeoutMs</c>、<c>timeoutMs</c>。
/// </para>
/// <para>
/// 失败理由：<c>target-missing</c> / <c>out-of-range</c> / <c>interaction-missing</c> /
/// <c>progress-timeout</c> / <c>confirm-failed</c>（Unconfirmed，不算成功）/ <c>position-unavailable</c> /
/// <c>templates-missing</c> / <c>templates-unreadable</c> / <c>templates-invalid</c> / <c>band-invalid</c> /
/// <c>activity-invalid</c> / <c>node-invalid</c> / <c>no-frame</c>。
/// </para>
/// <para>
/// <c>Resume = NotResumable</c>：采集是实时动作，半途续上会对着已经变了的画面继续按交互。
/// </para>
/// </summary>
internal sealed class GatherModule : ITaskModule
{
    public const string TaskId = "gather.job";

    public string Id => TaskId;

    public string Name => "采集/挖矿/砍树";

    public TaskCategory Category => TaskCategory.OneTime;

    public ResumePolicy Resume => ResumePolicy.NotResumable;

    public TaskGraph Build(TaskContext ctx, JsonNode? args)
    {
        var options = GatherArgs.Parse(args);
        var session = new GatherSession();
        return new TaskGraph(
            Id,
            Name,
            Category,
            new SequenceNode("root", new TaskNode[]
            {
                new ActionNode("gather.loop", (c, ct) => LoopAsync(c, options, session, ct), MaxAttempts: 1, Timeout: options.Timeout),
            }),
            new TaskOptions
            {
                HasIrreversibleSteps = false,
                Resume = Resume,
                DefaultStepTimeout = options.Timeout,
            });
    }

    private static async Task<ActionResult> LoopAsync(TaskContext ctx, GatherArgs args, GatherSession session, CancellationToken ct)
    {
        if (!args.ActivityValid) return ActionResult.Fail($"activity-invalid:{args.ActivityText}");
        if (!args.NodeValid) return ActionResult.Fail($"node-invalid:{args.NodeText}");

        if (session.Templates is null)
        {
            var path = args.TemplatesPath ?? Path.Combine(AppContext.BaseDirectory, InteractTemplateSet.DefaultFileName);
            try
            {
                session.Templates = InteractTemplateSet.Load(path);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return ActionResult.Fail($"templates-missing:{path}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return ActionResult.Fail($"templates-unreadable:{ex.Message}");
            }
            catch (FormatException ex)
            {
                return ActionResult.Fail($"templates-invalid:{ex.Message}");
            }
        }

        var templates = session.Templates!;
        if (!args.Options.Band.IsValid) return ActionResult.Fail($"band-invalid:{args.Options.Band}");

        // 跨重试复用同一个 job：重跑 action 等于把「按过几次交互、进度变过几次」一起清零。
        session.Job ??= new GatherJob(templates, args.Target, args.Options);
        var job = session.Job;

        ctx.Log.Info(
            $"gather start activity={args.Options.Activity}({GatherActivities.Describe(args.Options.Activity)}) " +
            $"template={args.Options.TemplateId} node={(args.Target is { } t ? $"{t.Id}@{t.Position.X:F1},{t.Position.Y:F1}" : "-")} " +
            $"radius={args.Options.RadiusMeters:F0}m interactRange={args.Options.InteractRangeMeters:F1}m " +
            $"band={args.Options.Band} source={templates.Source}");
        if (!string.Equals(templates.Source, "real", StringComparison.Ordinal))
        {
            ctx.Log.Info($"gather warn: 模板来源是 {templates.Source}，非真机截图模板，真机上只会空转");
        }

        long noFrameSince = 0;
        var lastLog = string.Empty;

        while (!job.Finished)
        {
            ct.ThrowIfCancellationRequested();
            await ctx.Pause.WaitIfPausedAsync(ct).ConfigureAwait(false);

            // 最小化/丢焦点不是失败：中断闸门关着就把这一段当暂停（1-2 的契约）。
            if (ctx.Interruption is { IsClosed: true })
            {
                noFrameSince = 0;
                await Task.Delay(args.DelayMs, ct).ConfigureAwait(false);
                continue;
            }

            // 没有可信坐标时“距离”这一栏是假的：宁可明确失败，也不要拿 0,0 去判 out-of-range。
            if (!ctx.TryPosition(out var snapshot)) return ActionResult.Fail(GatherReasons.PositionUnavailable);

            GatherTick tick;
            using (var frame = ctx.TryFrame())
            {
                if (frame?.Lease.Buffer is not { } buffer)
                {
                    noFrameSince = noFrameSince == 0 ? Environment.TickCount64 : noFrameSince;
                    if (Environment.TickCount64 - noFrameSince > args.NoFrameTimeoutMs)
                    {
                        return ActionResult.Fail("no-frame", needsRecovery: true);
                    }

                    await Task.Delay(args.DelayMs, ct).ConfigureAwait(false);
                    continue;
                }

                noFrameSince = 0;
                tick = job.Tick(buffer, new Vec2(snapshot.WorldX, snapshot.WorldZ), Clock.NowTicks());

                // 到位且有交互行：点交互行中心。取不到新鲜帧就报 no-frame——和「点了没生效」区分开。
                if (tick is { ShouldInteract: true, Target: { } row })
                {
                    var point = row.FrameCenter(frame.Lease.Meta);
                    if (!ctx.ClickFramePixel(point.X, point.Y))
                    {
                        return ActionResult.Fail($"no-frame:interact {job.Summary}", needsRecovery: true);
                    }
                }
            }

            if (tick.ShouldInteract)
            {
                ctx.ReportStep("gather.interact", TaskRunStatus.Running, $"{tick.Target?.TemplateId}@{tick.Target?.RowIndex} {tick.Reason}");
            }

            // 逐帧写会把日志刷成每秒 8 行：只在阶段/理由变化时记一条。
            var line = $"{tick.Stage}/{tick.Reason}";
            if (line != lastLog)
            {
                lastLog = line;
                ctx.Log.Info($"gather {line} {job.Summary}");
            }

            // 走到点位、还没进交互距离：只发意图（模块不碰移动输入）。
            if (tick is { Stage: GatherStage.Approach, ApproachTo: { } approach })
            {
                ctx.ReportStep("gather.approach", TaskRunStatus.Running, $"{approach.X:F1},{approach.Y:F1} d={tick.DistanceMeters:F1}m");
            }

            if (tick.Finished)
            {
                ctx.Checkpoint("gather.summary", $"{tick.Reason} {job.Summary}");
                if (!tick.Succeeded)
                {
                    ctx.ReportStep("gather.failed", TaskRunStatus.Failed, tick.Failure ?? tick.Reason);
                    ctx.Log.Warn($"gather failed {tick.Failure} {job.Summary}");
                    return ActionResult.Fail(tick.Failure ?? tick.Reason);
                }

                ctx.Log.Info($"gather done {job.Summary}");
                return ActionResult.Success;
            }

            await Task.Delay(args.DelayMs, ct).ConfigureAwait(false);
        }

        ctx.Checkpoint("gather.summary", job.Summary);
        return job.Succeeded ? ActionResult.Success : ActionResult.Fail(job.Failure ?? job.Reason);
    }
}

/// <summary>一次任务运行内跨 attempt 复用的东西：模板读一次、作业环建一次。</summary>
internal sealed class GatherSession
{
    public InteractTemplateSet? Templates { get; set; }

    public GatherJob? Job { get; set; }
}

/// <summary>参数解析单独一处：默认值就是产品默认值，测试只覆盖需要改的那几个。</summary>
internal sealed record GatherArgs(
    GatherOptions Options,
    GatherTarget? Target,
    string? TemplatesPath,
    bool ActivityValid,
    string? ActivityText,
    bool NodeValid,
    string? NodeText,
    int DelayMs,
    int NoFrameTimeoutMs,
    TimeSpan Timeout)
{
    public static GatherArgs Parse(JsonNode? args)
    {
        var activityText = Text(args, "activity");
        var activityValid = activityText is null;
        var activity = GatherActivity.Collect;
        if (activityText is not null) activityValid = GatherActivities.TryParse(activityText, out activity);

        InteractionBand band = InteractionBand.Default;
        if (Text(args, "band") is { } bandText)
        {
            // 解析失败时给一个非法条带，让上层报 band-invalid：错在参数上，就说参数错。
            band = InteractionBand.TryParse(bandText, out var parsed) ? parsed : default;
        }

        var options = new GatherOptions(activity)
        {
            Band = band,
            Mounted = Bool(args, "mounted") ?? false,
            InteractRangeMeters = Math.Clamp(Double(args, "interactRange") ?? 3.0, 0.5, 30.0),
            ProgressTimeoutMs = Math.Clamp(Double(args, "progressTimeoutMs") ?? 8000, 500, 600_000),
            ConfirmTimeoutMs = Math.Clamp(Double(args, "confirmTimeoutMs") ?? 1500, 100, 60_000),
            MinScore = Ratio(args, "minScore"),
        };
        if (Text(args, "target") is { } templateId) options = options with { TemplateId = templateId };

        var nodeText = Text(args, "node");
        var nodeValid = nodeText is null;
        GatherTarget? target = null;
        if (nodeText is not null)
        {
            if (TryParsePoint(nodeText, out var point))
            {
                nodeValid = true;
                target = new GatherTarget(Text(args, "nodeId") ?? "node", point);
            }
        }

        var timeoutMs = Math.Clamp(Int(args, "timeoutMs") ?? 180_000, 5_000, 1_800_000);
        return new GatherArgs(
            options,
            target,
            Text(args, "templates"),
            activityValid,
            activityText,
            nodeValid,
            nodeText,
            Math.Clamp(Int(args, "delayMs") ?? 120, 10, 5000),
            Math.Clamp(Int(args, "noFrameTimeoutMs") ?? 5000, 500, 60_000),
            TimeSpan.FromMilliseconds(timeoutMs));
    }

    /// <summary>"x,z" 形式的世界坐标。解析不出来就是参数错，交给上层报 node-invalid。</summary>
    internal static bool TryParsePoint(string text, out Vec2 point)
    {
        point = Vec2.Zero;
        var parts = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2) return false;
        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)) return false;
        if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var z)) return false;
        point = new Vec2(x, z);
        return true;
    }

    private static string? Text(JsonNode? args, string key)
    {
        var value = args?[key]?.ToString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static int? Int(JsonNode? args, string key)
        => int.TryParse(Text(args, key), out var value) ? value : null;

    private static double? Double(JsonNode? args, string key)
        => double.TryParse(Text(args, key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static bool? Bool(JsonNode? args, string key)
        => bool.TryParse(Text(args, key), out var value) ? value : null;

    /// <summary>阈值既收百分数（90）也收比例（0.9）：写成 0.9 时按比例理解，不再静默变回默认值。</summary>
    private static double? Ratio(JsonNode? args, string key)
    {
        if (Double(args, key) is not { } value) return null;
        return value > 1 ? value / 100.0 : value;
    }
}
