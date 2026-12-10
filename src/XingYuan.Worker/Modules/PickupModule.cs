using System.Globalization;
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
/// 失败理由：<c>templates-missing</c> / <c>templates-unreadable</c> / <c>templates-invalid</c> /
/// <c>band-invalid</c> / <c>config-invalid</c> / <c>no-frame</c>（含“点击时拿不到新鲜帧”）。
/// </para>
///
/// <para>
/// 注意 <c>Resume = NotResumable</c>：拾取是一次性实时动作，没有“从第 3 步续跑”的意义，
/// 半途续上的循环反而可能对着已经变了的画面继续点。声明在这里，可续列表与续跑守门都读它。
/// </para>
/// </summary>
internal sealed class PickupModule : ITaskModule
{
    public string Id => "pickup.rows";

    public string Name => "自动拾取与交互确认";

    public TaskCategory Category => TaskCategory.Realtime;

    public ResumePolicy Resume => ResumePolicy.NotResumable;

    public TaskGraph Build(TaskContext ctx, JsonNode? args)
    {
        var options = PickupArgs.Parse(args);
        var session = new PickupSession();
        return new TaskGraph(
            Id,
            Name,
            Category,
            new SequenceNode("root", new TaskNode[]
            {
                new ActionNode("pickup.loop", (c, ct) => LoopAsync(c, options, session, ct), MaxAttempts: 1, Timeout: options.Timeout),
            }),
            new TaskOptions
            {
                HasIrreversibleSteps = false,
                Resume = Resume,
                DefaultStepTimeout = options.Timeout,
            });
    }

    private static async Task<ActionResult> LoopAsync(TaskContext ctx, PickupArgs args, PickupSession session, CancellationToken ct)
    {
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
                // 文件在但读不出来（被独占/权限/坏盘）：不能报成“不存在”，否则排错方向全错。
                return ActionResult.Fail($"templates-unreadable:{ex.Message}");
            }
            catch (FormatException ex)
            {
                return ActionResult.Fail($"templates-invalid:{ex.Message}");
            }
        }

        var templates = session.Templates!;
        var band = args.Band ?? templates.Band ?? InteractionBand.Default;
        if (!band.IsValid) return ActionResult.Fail($"band-invalid:{band}");

        // 跨重试复用同一个 runner：窗口失焦/租约被抢会抛 InputBlockedException，TaskRunner 会重跑这个
        // action——每次重建 runner 等于把“点了多少下”“哪几行点过”一起清零，预算就管不住了。
        if (session.Runner is null)
        {
            try
            {
                session.Runner = new PickupRunner(templates, band, new PickupPolicy(templates, args.MinScore), args.Limits);
            }
            catch (ArgumentException ex)
            {
                return ActionResult.Fail($"config-invalid:{ex.Message}");
            }
        }

        var runner = session.Runner;

        if (args.MinScore is { } requested && Math.Abs(runner.Policy.MinScore - requested) > 1e-9)
        {
            // 越界阈值会被夹到 [0.3,0.99]：把生效值说出来，别让“我明明写了 1.5”变成静默失效。
            ctx.Log.Warn($"pickup minScore={requested:F3} 越界，实际生效 {runner.Policy.MinScore:F2}");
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
        var generation = ctx.Interruption?.Generation ?? 0;
        string? lastReject = null;
        var lastRejectRound = 0;
        while (!runner.Finished)
        {
            ct.ThrowIfCancellationRequested();
            await ctx.Pause.WaitIfPausedAsync(ct).ConfigureAwait(false);

            // 最小化/丢焦点不是失败：中断闸门关着就把这一段当暂停（1-2 的契约）。
            // 不认闸门的话 5s 的 noFrameTimeout 会在用户刚最小化时把整个任务判死，
            // 而闸门其实还在等用户切回来（深审 M4）。
            if (ctx.Interruption is { IsClosed: true })
            {
                noFrameSince = 0;
                await Task.Delay(args.DelayMs, ct).ConfigureAwait(false);
                continue;
            }

            // 中断代次变了 = 中断前的画面结论作废（1-2 的口径）：行号记忆必须清掉，
            // 否则切图/切窗后那一屏的行会被当成“已经点过”整片跳过（深审 S4）。
            if ((ctx.Interruption?.Generation ?? 0) != generation)
            {
                generation = ctx.Interruption?.Generation ?? generation;
                runner.ResetRows();
                ctx.Log.Info("pickup 中断代次变化，清空行号记忆");
            }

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
                        // 取不到新鲜帧不是“输入被拒”：真正的拒发是 InputBlockedException（另有重试路径），
                        // 这里报 no-frame 才能和“点了但没生效”区分开（深审 S2）。
                        if (!ctx.ClickFramePixel(point.X, point.Y)) throw new InvalidOperationException("stale-frame-for-click");
                    });
                }
                catch (InvalidOperationException ex) when (ex.Message == "stale-frame-for-click")
                {
                    return ActionResult.Fail($"no-frame:click {runner.Summary}", needsRecovery: true);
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
                    // 拒因在真机上每 120ms 复现一次，逐条写会把日志刷成每秒 8 行（AgentLog 每行都 Flush）。
                    // 只在拒因变化、或每 100 轮记一条，既不丢线索也不刷屏。
                    if (tick.Reason != lastReject || runner.Rounds - lastRejectRound >= 100)
                    {
                        ctx.Log.Info($"pickup skip {tick.Reason} rounds={runner.Rounds}");
                        lastReject = tick.Reason;
                        lastRejectRound = runner.Rounds;
                    }

                    break;
                case PickupKind.Finished:
                    break;
            }

            if (tick.ShouldBackoff) await Task.Delay(args.DelayMs, ct).ConfigureAwait(false);
        }

        ctx.Checkpoint("pickup.summary", $"{runner.FinishReason} {runner.Summary}");
        ctx.Log.Info($"pickup done {runner.FinishReason} {runner.Summary}");
        return ActionResult.Success;
    }
}

/// <summary>一次任务运行内跨 attempt 复用的东西：模板读一次、runner 建一次。</summary>
internal sealed class PickupSession
{
    public InteractTemplateSet? Templates { get; set; }

    public PickupRunner? Runner { get; set; }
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
            Ratio(args, "minScore"),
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

    /// <summary>阈值既收百分数（90）也收比例（0.9）：写成 0.9 时按比例理解，不再静默变回默认值。</summary>
    private static double? Ratio(JsonNode? args, string key)
    {
        if (!double.TryParse(Text(args, key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return null;
        return value > 1 ? value / 100.0 : value;
    }
}
