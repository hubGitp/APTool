using System.Text.Json;
using System.Text.Json.Nodes;
using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

namespace XingYuan.Worker.Modules;

/// <summary>
/// 登录 / 领奖 / 邮件 / 商城（<c>daily.claim</c>）。只做四件事：读参数、把帧喂给 <see cref="DailyRunner"/>、
/// 把点击交给 <see cref="TaskContext.ClickFramePixel"/>、把结论写进日志与台账。点不点、点哪个、
/// 今天领没领过全在 Core 里，那里能用合成帧做实打实的断言。
///
/// <para>
/// 参数（全部可选）：<c>anchors</c>、<c>sections</c>（<c>login,reward,mail,shop</c>，缺省全做）、
/// <c>clickDelayMs</c>、<c>pageWaitMs</c>、<c>claimSettleMs</c>、<c>closeWaitMs</c>、<c>loginWaitMs</c>、
/// <c>maxPopups</c>、<c>maxClicksPerSection</c>、<c>guardHours</c>、<c>resetHour</c>、<c>delayMs</c>、
/// <c>maxDurationMs</c>、<c>timeoutMs</c>、<c>noFrameTimeoutMs</c>。
/// </para>
/// <para>
/// 失败理由：<c>anchors-missing/unreadable/invalid</c>、<c>daily-controls-missing:&lt;名&gt;</c>、
/// <c>section-invalid:…</c>、<c>config-invalid:&lt;字段&gt;</c>、<c>daily-ledger-unreadable:…</c>、
/// <c>daily-ledger-unwritable:…</c>、<c>daily-entry-missing:&lt;分区&gt;</c>、<c>page-unreachable:…</c>、
/// <c>claim-missing:…</c>、<c>&lt;目标&gt;-unconfirmed:&lt;分区&gt;</c>（如 <c>claim-unconfirmed:reward</c>）、<c>popup-stuck:…</c>、<c>scene-unexpected:login</c>、
/// <c>no-frame</c>、<c>interrupted:&lt;原因&gt;</c>（暂停或中断停摆超过步超时的一半，自己收场而不是等框架裸取消）。
/// <c>already-claimed</c>／<c>empty</c> 是正常收工，不是失败。
/// </para>
/// <para>
/// <c>HasIrreversibleSteps = true</c>：一次点击就是一次真实领取。回放用的是假输入后端，
/// 而且回放只建得出 <c>replay</c> 任务图，所以重放不会替你把今天的奖领掉。
/// </para>
/// </summary>
internal sealed class DailyModule : ITaskModule
{
    public string Id => "daily.claim";

    public string Name => "登录与日常领取";

    public TaskCategory Category => TaskCategory.OneTime;

    public ResumePolicy Resume => ResumePolicy.NotResumable;

    public TaskGraph Build(TaskContext ctx, JsonNode? args)
    {
        var options = DailyArgs.Parse(args);
        var session = new DailySession();
        return new TaskGraph(
            Id,
            Name,
            Category,
            new SequenceNode("root", new TaskNode[]
            {
                new ActionNode("daily.run", (c, ct) => RunAsync(c, options, session, ct), MaxAttempts: 1, Timeout: options.Timeout),
            }),
            new TaskOptions
            {
                HasIrreversibleSteps = true,
                Resume = Resume,
                DefaultStepTimeout = options.Timeout,
            });
    }

    private static async Task<ActionResult> RunAsync(
        TaskContext ctx, DailyArgs args, DailySession session, CancellationToken ct)
    {
        if (!DailySections.TryParse(args.Sections, out var sections, out var sectionError))
        {
            // 分区名写错就停：默默按「全做」跑一遍等于替用户点了不想点的分区。
            return ActionResult.Fail(sectionError ?? "section-invalid");
        }

        if (args.ConfigError is { } configParseError)
        {
            // 写了但不是数字（如 resetHour:"二十"）：退回默认值等于悄悄改掉去重窗口，必须报错。
            return ActionResult.Fail(configParseError);
        }

        if (!args.Limits.TryValidate(out var configError))
        {
            return ActionResult.Fail(configError ?? "config-invalid");
        }

        if (session.Runner is null)
        {
            var prepared = Prepare(ctx, args, sections, session);
            if (prepared is { } failed) return failed;
        }

        var runner = session.Runner!;
        long noFrameSince = 0;
        string? lastWait = null;
        var loggedClicks = 0;

        // 停摆（暂停 / 中断闸门关着）不推进状态机时钟，但外层步超时是按真实墙钟走的（TaskRunner 的
        // CancelAfter）。所以这两段停摆的总量必须有上限：吃满步超时的一半就自己以具名理由收场，
        // 否则框架取消会抢在前面，收场只剩裸 timeout、连 daily.summary 都写不出来。
        // 没帧的等待不在此列：它自己就有 noFrameTimeoutMs（≤60s）上限，到点直接报 no-frame。
        var stallBudgetMs = Math.Clamp((long)args.Timeout.TotalMilliseconds / 2, 15_000, 600_000);
        long stalledMs = 0;
        ActionResult? verdict = null;

        try
        {
            while (!runner.Finished)
            {
                ct.ThrowIfCancellationRequested();

                // 暂停、中断、没帧这三段等待都不推进状态机时钟（见 Absorb）：不扣的话，
                // 用户暂停几秒再恢复就会当场撞上 8 秒开页闸门，整轮判 daily-entry-missing。
                // 扣完无条件算账：Pause 可能恰好落在采样与 WaitIfPausedAsync 的锁检查之间，
                // 那一瞬的采样值是旧的，只有无条件扣才不会把整段暂停漏掉。
                var stall = Environment.TickCount64;
                await ctx.Pause.WaitIfPausedAsync(ct).ConfigureAwait(false);
                var pausedMs = Absorb(runner, stall);
                stalledMs += pausedMs;
                if (pausedMs >= 1_000 && stalledMs > stallBudgetMs)
                {
                    verdict = ActionResult.Fail("interrupted:paused-too-long", needsRecovery: true);
                    break;
                }

                // 最小化/丢焦点不是失败：中断闸门关着就当暂停（1-2 的契约）。
                if (ctx.Interruption is { IsClosed: true } gate)
                {
                    noFrameSince = 0;
                    stall = Environment.TickCount64;
                    await Task.Delay(args.DelayMs, ct).ConfigureAwait(false);
                    stalledMs += Absorb(runner, stall);
                    if (stalledMs > stallBudgetMs)
                    {
                        verdict = ActionResult.Fail($"interrupted:{gate.Reason}", needsRecovery: true);
                        break;
                    }

                    continue;
                }

                DailyTick tick;
                using (var frame = ctx.TryFrame())
                {
                    if (frame?.Lease.Buffer is not { } buffer)
                    {
                        noFrameSince = noFrameSince == 0 ? Environment.TickCount64 : noFrameSince;
                        if (Environment.TickCount64 - noFrameSince > args.NoFrameTimeoutMs)
                        {
                            verdict = ActionResult.Fail("no-frame", needsRecovery: true);
                            break;
                        }

                        stall = Environment.TickCount64;
                        await Task.Delay(args.DelayMs, ct).ConfigureAwait(false);
                        Absorb(runner, stall);
                        continue;
                    }

                    noFrameSince = 0;
                    try
                    {
                        tick = runner.Tick(buffer, NowTicks(), point =>
                        {
                            // 取不到新鲜帧不是「输入被拒」：报 no-frame 才能和「点了但没生效」区分开。
                            if (!ctx.ClickFramePixel(point.X, point.Y)) throw new StaleFrameException();
                        });
                    }
                    catch (StaleFrameException)
                    {
                        verdict = ActionResult.Fail($"no-frame:click {runner.Summary}", needsRecovery: true);
                        break;
                    }
                    catch (DailyDataException ex)
                    {
                        // 台账不可用 = 不知道今天领过没有。这里必须停：继续点就是在赌重复领取。
                        verdict = ActionResult.Fail(ex.Reason);
                        break;
                    }
                }

                switch (tick.Kind)
                {
                    case DailyKind.Clicked:
                        ctx.ReportStep("daily.click", TaskRunStatus.Running, $"{tick.Target} {tick.Reason}");
                        if (runner.Clicks - loggedClicks >= 20)
                        {
                            loggedClicks = runner.Clicks;
                            ctx.Log.Info($"daily.tick {runner.Summary} target={tick.Target}");
                        }

                        break;
                    case DailyKind.Advanced:
                        // 分区进展（已领/空/跳过/进下一区）记一条就够：这是真机上唯一看得懂的进度。
                        ctx.Log.Info($"daily {tick.Reason} clicks={runner.Clicks}");
                        break;
                    case DailyKind.Waited:
                        // 真机上「等」是常态（每帧一次）：只在理由变化时记一条，别把日志刷爆。
                        if (tick.Reason != lastWait)
                        {
                            lastWait = tick.Reason;
                            ctx.Log.Info($"daily wait {tick.Reason} section={tick.Section} clicks={runner.Clicks}");
                        }

                        break;
                    case DailyKind.Failed:
                        ctx.Log.Warn($"daily failed: {tick.Reason}");
                        break;
                    case DailyKind.Finished:
                        break;
                }

                await Task.Delay(args.DelayMs, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            // 被取消（停止 / 步超时）时状态机没走完：汇总照样留一条，事后才不是只有裸 timeout 可查。
            if (!runner.Finished) ctx.Log.Warn($"daily 未收工即结束（取消或超时）：{runner.Summary}");
        }

        var result = verdict ?? (string.Equals(runner.FinishReason, "done", StringComparison.Ordinal)
            ? ActionResult.Success
            : ActionResult.Fail(runner.FinishReason));

        // 每条退出路径都留汇总（含 no-frame、台账不可用）：只写成功路径的话，失败时台账里只剩
        // finally 的一句 Warn，查不到「领到哪一步、点了多少次」。
        ctx.ReportStep("daily.summary", result.Ok ? TaskRunStatus.Succeeded : TaskRunStatus.Failed, runner.Summary);
        ctx.Log.Info(runner.Summary);
        return result;
    }


    /// <summary>锚点与台账只准备一次（跨 attempt 复用）：重跑一次 action 不该把预算和去重结论清零。</summary>
    private static ActionResult? Prepare(
        TaskContext ctx, DailyArgs args, IReadOnlyList<string> sections, DailySession session)
    {
        var path = args.AnchorsPath ?? Path.Combine(AppContext.BaseDirectory, "anchors.json");
        DailyControls controls;
        try
        {
            controls = DailyControls.Load(path, sections);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return ActionResult.Fail($"anchors-missing:{path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ActionResult.Fail($"anchors-unreadable:{ex.Message}");
        }
        catch (DailyDataException ex)
        {
            return ActionResult.Fail(ex.Reason);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return ActionResult.Fail($"anchors-invalid:{ex.Message}");
        }
        catch (ArgumentException ex)
        {
            // 阈值越界、场景名未知、灰度长度不足都是 Math/解析边界：归到 anchors-invalid，别让它变成通用异常。
            return ActionResult.Fail($"anchors-invalid:{ex.Message}");
        }

        var ledgerPath = DailyLedger.ResolvePath(ctx.DataDirectory);

        // 台账记的是「日期 + 时刻」，用的是墙钟；TickCount64 那种开机时长只能给状态机做冷却，
        // 一旦写进台账，机器重启后每条记录都会变成「未来」，四个分区被永久误判成今天已领。
        var ledger = new DailyClaimLog(
            new DailyLedger(ledgerPath),
            DailyClock.DateKey(DateTimeOffset.Now, args.Limits.ResetHour),
            WallTicks,
            args.Limits.GuardHours,
            ctx.Log.Warn);

        session.Controls = controls;
        session.Log = ledger;
        session.Runner = new DailyRunner(controls, ledger, args.Limits, sections);

        ctx.Log.Info(
            $"daily start source={string.Join('|', controls.Sources)} controls={controls.ControlCount} " +
            $"sections={string.Join(',', sections)} date={ledger.DateKey} ledger={ledgerPath}");
        if (!controls.AllReal)
        {
            // 合成占位模板在真机上分数≈0：说清楚，免得以后有人拿占位数据怀疑识别坏了。
            ctx.Log.Warn($"daily warn: 锚点来源是 {string.Join('|', controls.Sources)}，非真机截图锚点，真机上只会因缺少控件失败");
        }

        return null;
    }

    private static long NowTicks() => Environment.TickCount64 * TimeSpan.TicksPerMillisecond;

    /// <summary>把一段停摆（暂停 / 中断 / 没帧）扣出状态机时钟，返回扣掉的毫秒数（供停摆预算记账）。</summary>
    private static long Absorb(DailyRunner runner, long startedAt)
    {
        var idle = Environment.TickCount64 - startedAt;
        if (idle <= 0) return 0;
        runner.AddIdleMs(idle);
        return idle;
    }

    /// <summary>落盘的台账时间一律用墙钟（UTC ticks）：跨重启仍然单调，和开机时长无关。</summary>
    private static long WallTicks() => DateTimeOffset.UtcNow.UtcTicks;
}

/// <summary>一次任务运行内跨 attempt 复用的东西：锚点读一次、台账读一次、runner 建一次。</summary>
internal sealed class DailySession
{
    public DailyControls? Controls { get; set; }

    public DailyClaimLog? Log { get; set; }

    public DailyRunner? Runner { get; set; }
}

/// <summary>参数解析单独一处：默认值就是产品默认值，写错的数值不 clamp 而是让校验报 <c>config-invalid</c>。</summary>
internal sealed record DailyArgs(
    string? AnchorsPath,
    string? Sections,
    DailyLimits Limits,
    int DelayMs,
    int NoFrameTimeoutMs,
    TimeSpan Timeout,
    string? ConfigError)
{
    public static DailyArgs Parse(JsonNode? args)
    {
        var defaults = new DailyLimits();
        string? configError = null;

        // 「没给这个参数」和「给了但解析不了」必须分开：前者用默认值，后者报 config-invalid。
        int? Num(string key)
        {
            var text = Text(args, key);
            if (text is null) return null;
            if (int.TryParse(text, out var value)) return value;
            configError ??= $"config-invalid:{key}";
            return null;
        }

        var maxDurationMs = Clamp(Num("maxDurationMs") ?? 600_000, 60_000, 6 * 3_600_000);

        var limits = new DailyLimits(
            Num("clickDelayMs") ?? defaults.ClickDelayMs,
            Num("pageWaitMs") ?? defaults.PageWaitMs,
            Num("claimSettleMs") ?? defaults.ClaimSettleMs,
            Num("closeWaitMs") ?? defaults.CloseWaitMs,
            Num("maxPopups") ?? defaults.MaxPopups,
            Num("maxClicksPerSection") ?? defaults.MaxClicksPerSection,
            Num("guardHours") ?? defaults.GuardHours,
            Num("resetHour") ?? defaults.ResetHour,
            Num("loginWaitMs") ?? defaults.LoginWaitMs);

        // 外层步超时必须比内置闸门更宽：相等时框架取消会抢在 runner 收尾前，连 daily.summary 都不写。
        // 默认值按闸门总预算推导（而不是钉死 630 秒）：loginWaitMs 给到 600 秒时，钉死的值必然提前取消。
        var floorMs = Clamp(limits.MinimumStepTimeoutMs, 60_000, MaxStepTimeoutMs);
        var requestedMs = Num("timeoutMs");
        if (requestedMs is { } explicitMs && explicitMs < floorMs)
        {
            // 写小了不悄悄放大：那等于替用户改意图，直接报 config-invalid 让他自己看。
            configError ??= "config-invalid:timeoutMs";
        }

        var timeoutMs = Clamp(
            requestedMs ?? Math.Max(maxDurationMs + 30_000L, floorMs + 30_000L),
            60_000,
            MaxStepTimeoutMs);

        return new DailyArgs(
            Text(args, "anchors"),
            Text(args, "sections"),
            limits,
            Clamp(Num("delayMs") ?? 120, 10, 5000),
            Clamp(Num("noFrameTimeoutMs") ?? 30_000, 500, 60_000),
            TimeSpan.FromMilliseconds(timeoutMs),
            configError);
    }

    /// <summary>步超时上限：比 maxDurationMs 的 6 小时上限再留 2 分钟余量，免得「按上限推导的默认值」被自己的上限卡掉。</summary>
    private const long MaxStepTimeoutMs = 6 * 3_600_000L + 120_000L;

    private static long Clamp(long value, long min, long max) => Math.Clamp(value, min, max);

    private static int Clamp(int value, int min, int max) => Math.Clamp(value, min, max);

    private static string? Text(JsonNode? args, string key)
    {
        var value = args?[key]?.ToString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
