using System.Text.Json;
using System.Text.Json.Nodes;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

namespace XingYuan.Worker.Modules;

/// <summary>
/// 剧情跳过与选项确认（<c>dialog.skip</c>）。只做三件事：读参数、把帧喂给 <see cref="DialogRunner"/>、
/// 把结论写进日志/台账。点不点、点哪个全在 Core 里，那里能用合成帧做确定性断言。
///
/// <para>
/// 参数（全部可选）：<c>anchors</c>、<c>choice</c>（<c>first</c>｜<c>nth:N</c>）、<c>maxClicks</c>、
/// <c>idleFinishMs</c>、<c>maxDurationMs</c>、<c>delayMs</c>、<c>timeoutMs</c>、<c>noFrameTimeoutMs</c>。
/// </para>
/// <para>
/// 失败理由：<c>anchors-missing</c> / <c>anchors-unreadable</c> / <c>anchors-invalid</c> /
/// <c>dialog-controls-missing:&lt;名&gt;</c> / <c>band-invalid:…</c> / <c>choice-invalid</c> /
/// <c>config-invalid</c> / <c>no-frame</c>。空转收工（<c>no-controls</c>/<c>budget</c>/<c>timeout</c>）不是失败。
/// </para>
/// <para>
/// <c>Resume = NotResumable</c>：剧情跳过是实时动作，半途续上会对着已经变了的画面继续点。
/// 声明在这里，可续列表与续跑守门都读它。
/// </para>
/// </summary>
internal sealed class DialogModule : ITaskModule
{
    public string Id => "dialog.skip";

    public string Name => "剧情跳过与选项确认";

    public TaskCategory Category => TaskCategory.Realtime;

    public ResumePolicy Resume => ResumePolicy.NotResumable;

    public TaskGraph Build(TaskContext ctx, JsonNode? args)
    {
        var options = DialogArgs.Parse(args);
        var session = new DialogSession();
        return new TaskGraph(
            Id,
            Name,
            Category,
            new SequenceNode("root", new TaskNode[]
            {
                new ActionNode("dialog.loop", (c, ct) => LoopAsync(c, options, session, ct), MaxAttempts: 1, Timeout: options.Timeout),
            }),
            new TaskOptions
            {
                HasIrreversibleSteps = false,
                Resume = Resume,
                DefaultStepTimeout = options.Timeout,
            });
    }

    private static async Task<ActionResult> LoopAsync(TaskContext ctx, DialogArgs args, DialogSession session, CancellationToken ct)
    {
        if (!DialogChoice.TryParse(args.Choice, out var choice))
        {
            // 选项口径是硬约定：写错了就停，别默默按 first 跑一整段剧情。
            return ActionResult.Fail($"choice-invalid:{args.Choice}");
        }

        if (session.Controls is null)
        {
            var path = args.AnchorsPath ?? Path.Combine(AppContext.BaseDirectory, "anchors.json");
            try
            {
                session.Controls = DialogControls.Load(path);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return ActionResult.Fail($"anchors-missing:{path}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return ActionResult.Fail($"anchors-unreadable:{ex.Message}");
            }
            catch (DialogDataException ex)
            {
                return ActionResult.Fail(ex.Reason);
            }
            catch (Exception ex) when (ex is FormatException or JsonException)
            {
                return ActionResult.Fail($"anchors-invalid:{ex.Message}");
            }
        }

        var controls = session.Controls!;

        // 跨重试复用同一个 runner：重跑 action 等于把「点了多少下 / 哪页点过」清零，预算就管不住了。
        session.Runner ??= new DialogRunner(controls, args.Limits, choice);
        var runner = session.Runner;

        ctx.Log.Info(
            $"dialog start source={controls.Source} band={controls.Band} controls={controls.ControlCount} choice={choice.Text} " +
            $"maxClicks={args.Limits.MaxClicks} idleFinishMs={args.Limits.IdleFinishMs} delayMs={args.DelayMs}");
        if (!string.Equals(controls.Source, "real", StringComparison.Ordinal))
        {
            // 合成占位模板在真机上分数≈0：说清楚，免得以后有人拿占位数据怀疑识别坏了。
            ctx.Log.Info($"dialog warn: 锚点来源是 {controls.Source}，非真机截图锚点，真机上只会空转");
        }

        long noFrameSince = 0;
        var generation = ctx.Interruption?.Generation ?? 0;
        string? lastWait = null;
        var loggedClicks = 0;

        while (!runner.Finished)
        {
            ct.ThrowIfCancellationRequested();
            await ctx.Pause.WaitIfPausedAsync(ct).ConfigureAwait(false);

            // 最小化/丢焦点不是失败：中断闸门关着就当暂停（1-2 的契约）。
            if (ctx.Interruption is { IsClosed: true })
            {
                noFrameSince = 0;
                await Task.Delay(args.DelayMs, ct).ConfigureAwait(false);
                continue;
            }

            // 中断代次变了 = 中断前的画面结论作废：页面记忆必须清掉（1-4 的 ResetRows 教训）。
            if ((ctx.Interruption?.Generation ?? 0) != generation)
            {
                generation = ctx.Interruption?.Generation ?? generation;
                runner.Reset();
                ctx.Log.Info("dialog 中断代次变化，清空页面记忆");
            }

            DialogTick tick;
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
                    tick = runner.Tick(buffer, NowTicks(), point =>
                    {
                        // 取不到新鲜帧不是「输入被拒」：这里报 no-frame 才能和「点了但没生效」区分开。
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
                case DialogKind.Clicked:
                    ctx.ReportStep("dialog.click", TaskRunStatus.Running, $"{tick.Target} {tick.Reason}");
                    if (runner.Clicks - loggedClicks >= 20)
                    {
                        loggedClicks = runner.Clicks;
                        ctx.Log.Info($"dialog.tick clicks={runner.Clicks} pages={runner.Pages} choices={runner.Choices} target={tick.Target}");
                    }

                    break;
                case DialogKind.Waited:
                    // 真机上「等」是常态（每帧一次）：只在等待理由变化时记一条，别把日志刷成每秒 8 行。
                    if (tick.Reason != lastWait)
                    {
                        lastWait = tick.Reason;
                        ctx.Log.Info($"dialog wait {tick.Reason} clicks={runner.Clicks} pages={runner.Pages}");
                    }

                    break;
                case DialogKind.Finished:
                    break;
            }

            await Task.Delay(args.DelayMs, ct).ConfigureAwait(false);
        }

        ctx.Checkpoint("dialog.summary", runner.Summary);
        ctx.Log.Info(runner.Summary);
        return ActionResult.Success;
    }

    private static long NowTicks() => Environment.TickCount64 * TimeSpan.TicksPerMillisecond;
}

/// <summary>一次任务运行内跨 attempt 复用的东西：锚点读一次、runner 建一次。</summary>
internal sealed class DialogSession
{
    public DialogControls? Controls { get; set; }

    public DialogRunner? Runner { get; set; }
}

/// <summary>参数解析单独一处：默认值就是产品默认值，测试只覆盖需要改的那几个。</summary>
internal sealed record DialogArgs(
    string? AnchorsPath,
    string? Choice,
    DialogLimits Limits,
    int DelayMs,
    int NoFrameTimeoutMs,
    TimeSpan Timeout)
{
    public static DialogArgs Parse(JsonNode? args)
    {
        var maxClicks = Clamp(Int(args, "maxClicks") ?? 200, 0, DialogLimits.MaxClicksCap);
        var idleFinishMs = Clamp(Int(args, "idleFinishMs") ?? 6000, 500, 600_000);
        var maxDurationMs = Clamp(Int(args, "maxDurationMs") ?? 900_000, 1000, 6 * 3_600_000);

        // 外层步超时必须比 runner 自己的时长上限宽：相等时框架取消会抢在 Finished("timeout") 前面，
        // 终态被记成框架超时、连 dialog.summary 都不写，点击计数全丢（深审 M3）。
        var timeoutMs = Clamp(Int(args, "timeoutMs") ?? (maxDurationMs + 30_000), 5_000, 1_800_000);
        if (timeoutMs <= maxDurationMs) maxDurationMs = Math.Max(1000, timeoutMs - 20_000);

        // 「没有新帧」必须比「空闲收工」判得晚：画面静止时既识别不了也点不了（点击要求 ≤400ms 新鲜帧），
        // 5s 就判死会和 6s 正常收工的口径打架；多给一个窗口等画面重新动起来（深审 M4）。
        var noFrameTimeoutMs = Clamp(
            Int(args, "noFrameTimeoutMs") ?? Math.Max(30_000, idleFinishMs * 3), 500, 60_000);

        return new DialogArgs(
            Text(args, "anchors"),
            Text(args, "choice"),
            new DialogLimits(
                maxClicks,
                Clamp(Int(args, "delayMs") ?? DialogLimits.MinDelayMs, 100, 5000),
                Clamp(Int(args, "retryMs") ?? 3000, 500, 60_000),
                Clamp(Int(args, "maxRetries") ?? 2, 0, 5),
                idleFinishMs,
                maxDurationMs),
            Clamp(Int(args, "delayMs") ?? 120, 10, 5000),
            noFrameTimeoutMs,
            TimeSpan.FromMilliseconds(timeoutMs));
    }

    private static int Clamp(int value, int min, int max) => Math.Clamp(value, min, max);

    private static string? Text(JsonNode? args, string key)
    {
        var value = args?[key]?.ToString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static int? Int(JsonNode? args, string key)
        => int.TryParse(Text(args, key), out var value) ? value : null;
}
