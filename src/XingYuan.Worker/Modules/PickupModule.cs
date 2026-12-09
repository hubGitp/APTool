using System.Text.Json.Nodes;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

namespace XingYuan.Worker.Modules;

/// <summary>
/// 自动拾取与交互确认（<c>pickup.rows</c>）。任务本身只做三件事：
/// 读参数、把帧喂给 <see cref="PickupRunner"/>、把结论写进日志/台账。
/// 判断“点不点、点完算不算数”全在 Core 里，那里能用合成帧做确定性断言。
///
/// <para>
/// 参数（全部可选）：<c>templates</c> 模板文件路径、<c>band</c> "x,y,w,h,row" 条带覆盖、
/// <c>maxClicks</c>、<c>maxRounds</c>、<c>minScore</c>、<c>delayMs</c>、<c>timeoutMs</c>。
/// </para>
///
/// <para>
/// 注意 <c>Resume = FromStart</c>：拾取是一次性实时动作，没有“从第 3 步续跑”的意义，
/// 半途续上的循环反而可能对着已经变了的画面继续点。
/// </para>
/// </summary>
internal sealed class PickupModule : ITaskModule
{
    public string Id => "pickup.rows";

    public string Name => "自动拾取与交互确认";

    public TaskCategory Category => TaskCategory.Realtime;

    public TaskGraph Build(TaskContext ctx, JsonNode? args)
    {
        var options = PickupArgs.Parse(args);
        return new TaskGraph(
            Id,
            Name,
            Category,
            new SequenceNode("root", new TaskNode[]
            {
                new ActionNode("pickup.loop", (c, ct) => LoopAsync(c, options, ct), MaxAttempts: 1, Timeout: options.Timeout),
            }),
            new TaskOptions
            {
                HasIrreversibleSteps = false,
                Resume = ResumePolicy.FromStart,
                DefaultStepTimeout = options.Timeout,
            });
    }

    private static async Task<ActionResult> LoopAsync(TaskContext ctx, PickupArgs args, CancellationToken ct)
    {
        var path = args.TemplatesPath ?? Path.Combine(AppContext.BaseDirectory, InteractTemplateSet.DefaultFileName);
        InteractTemplateSet templates;
        try
        {
            templates = InteractTemplateSet.Load(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return ActionResult.Fail($"templates-missing:{path}");
        }
        catch (FormatException ex)
        {
            return ActionResult.Fail($"templates-invalid:{ex.Message}");
        }

        var band = args.Band ?? templates.Band ?? InteractionBand.Default;
        if (!band.IsValid) return ActionResult.Fail($"band-invalid:{band}");

        PickupRunner runner;
        try
        {
            runner = new PickupRunner(templates, band, new PickupPolicy(templates, args.MinScore), args.Limits);
        }
        catch (ArgumentException ex)
        {
            return ActionResult.Fail($"config-invalid:{ex.Message}");
        }

        ctx.Log.Info(
            $"pickup start templates={templates.Count} source={templates.Source} band={band} min={runner.Policy.MinScore:F2} " +
            $"maxClicks={args.Limits.MaxClicks} maxRounds={args.Limits.MaxRounds}");
        if (!string.Equals(templates.Source, "real", StringComparison.Ordinal))
        {
            // 合成模板对真机几乎必然低分：说清楚，免得以后有人拿着占位模板怀疑识别坏了。
            ctx.Log.Info($"pickup warn: 模板来源是 {templates.Source}，非真机截图模板，真机上只会空转");
        }

        long noFrameSince = 0;
        while (!runner.Finished)
        {
            ct.ThrowIfCancellationRequested();
            await ctx.Pause.WaitIfPausedAsync(ct).ConfigureAwait(false);

            PickupTick tick;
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
                try
                {
                    tick = runner.Tick(buffer, point =>
                    {
                        if (!ctx.ClickFramePixel(point.X, point.Y)) throw new InvalidOperationException("input-denied");
                    });
                }
                catch (InvalidOperationException ex) when (ex.Message == "input-denied")
                {
                    return ActionResult.Fail($"input-denied:{runner.Summary}");
                }
            }

            switch (tick.Kind)
            {
                case PickupKind.Clicked when tick.Target is { } target:
                    ctx.ReportStep($"pickup.click.{target.RowIndex}", TaskRunStatus.Running, $"{target.TemplateId}@{target.RowIndex} {target.Score:F3}");
                    break;
                case PickupKind.Confirmed:
                case PickupKind.Unconfirmed:
                    ctx.Checkpoint($"pickup.row.{tick.Target?.RowIndex ?? -1}", $"{tick.Reason}:{tick.Target?.TemplateId}");
                    break;
                case PickupKind.Rejected:
                    ctx.Log.Info($"pickup skip {tick.Reason}");
                    break;
                case PickupKind.Finished:
                    break;
            }

            if (tick.ShouldBackoff) await Task.Delay(args.DelayMs, ct).ConfigureAwait(false);
        }

        ctx.Checkpoint("pickup.summary", runner.Summary);
        ctx.Log.Info($"pickup done {runner.Summary}");
        return ActionResult.Success;
    }
}

/// <summary>参数解析单独一处：默认值就是产品默认值，测试只覆盖需要改的那几个。</summary>
internal sealed record PickupArgs(
    string? TemplatesPath,
    InteractionBand? Band,
    double? MinScore,
    PickupLimits Limits,
    int DelayMs,
    int NoFrameTimeoutMs,
    TimeSpan Timeout)
{
    public static PickupArgs Parse(JsonNode? args)
    {
        var templates = Text(args, "templates");
        InteractionBand? band = null;
        var bandText = Text(args, "band");
        if (bandText is not null)
        {
            // 解析失败时给一个非法条带，让上层报 band-invalid：错在参数上，就说参数错。
            band = InteractionBand.TryParse(bandText, out var parsed) ? parsed : default;
        }

        var delayMs = Math.Clamp(Int(args, "delayMs") ?? 120, 10, 5000);
        var timeoutMs = Int(args, "timeoutMs") ?? 180_000;
        return new PickupArgs(
            templates,
            band,
            Int(args, "minScore") is { } percent ? percent / 100.0 : null,
            new PickupLimits(
                Math.Clamp(Int(args, "maxClicks") ?? 20, 1, 500),
                Math.Clamp(Int(args, "maxRounds") ?? 600, 1, 20_000)),
            delayMs,
            Math.Clamp(Int(args, "noFrameTimeoutMs") ?? 5000, 500, 60_000),
            TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 5_000, 1_800_000)));
    }

    private static string? Text(JsonNode? args, string key)
    {
        var value = args?[key]?.ToString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static int? Int(JsonNode? args, string key)
        => int.TryParse(Text(args, key), out var value) ? value : null;
}
