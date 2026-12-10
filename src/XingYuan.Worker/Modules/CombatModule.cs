using System.Globalization;
using System.Text.Json.Nodes;
using XingYuan.Core.Combat;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Tasks;

namespace XingYuan.Worker.Modules;

/// <summary>
/// 大世界战斗模板（<c>combat.template</c>）：三槽轮换、破韧 F、血量换人。
/// 决策全在 <see cref="CombatDecisionTable"/>（纯函数，不看时钟、不取随机数）；
/// 本模块只做三件事：取战斗状态、把状态喂给决策表、把“本帧按什么键、为什么”落日志/台账。
///
/// <para>
/// <b>不做输入注入</b>：本批交付的是决策表本身，按不按由以后的真机发键层决定（计划 §4 第 1 条
/// 本期不做真实游戏内闭环）。所以模块不会调用任何 Input 接口，台账里能看到它“想按什么”。
/// </para>
///
/// <para>
/// 战斗状态源：真机状态（血量/破韧/距离）需要 1-8 定位器 + 战斗状态识别，都还没接。
/// 本批只认一份 JSON 快照文件（<c>stateFile</c>），见 <see cref="CombatSnapshot"/> 的注释。
/// 没有状态源时明确失败 <c>state-unconfigured</c>，绝不空转报成功。
/// </para>
///
/// <para>
/// 参数（全部可选）：<c>stateFile</c>、<c>hpSwapThreshold</c>（默认 0.30，也收 30）、
/// <c>attackRange</c>（默认 20 米）、<c>enemyTimeoutMs</c>（默认 30000）、<c>maxDurationMs</c>（默认 60000）、
/// <c>delayMs</c>、<c>timeoutMs</c>。
/// </para>
/// <para>
/// 失败理由：<c>state-unconfigured</c> / <c>state-missing:&lt;path&gt;</c> / <c>state-invalid:…</c> /
/// <c>enemy-missing</c>（敌人丢失超过阈值）/ <c>config-invalid:…</c>。
/// </para>
/// </summary>
internal sealed class CombatModule : ITaskModule
{
    public const string TaskId = "combat.template";

    public string Id => TaskId;

    public string Name => "大世界战斗模板";

    public TaskCategory Category => TaskCategory.Realtime;

    /// <summary>战斗模板随画面变化触发，半途续上会对着已经变了的局面按上一帧的结论。</summary>
    public ResumePolicy Resume => ResumePolicy.NotResumable;

    public TaskGraph Build(TaskContext ctx, JsonNode? args)
    {
        var options = CombatArgs.Parse(args);
        var session = new CombatSession();
        return new TaskGraph(
            Id,
            Name,
            Category,
            new SequenceNode("root", new TaskNode[]
            {
                new ActionNode("combat.loop", (c, ct) => LoopAsync(c, options, session, ct), MaxAttempts: 1, Timeout: options.Timeout),
            }),
            new TaskOptions
            {
                HasIrreversibleSteps = false,
                Resume = Resume,
                DefaultStepTimeout = options.Timeout,
            });
    }

    private static async Task<ActionResult> LoopAsync(TaskContext ctx, CombatArgs args, CombatSession session, CancellationToken ct)
    {
        if (args.StatePath is not { } statePath)
        {
            // 没有状态源就没什么可决策的：明确失败，不空转报成功（计划 §6 第 3 条）。
            return ActionResult.Fail("state-unconfigured");
        }

        if (!optionValid(args.Options)) return ActionResult.Fail("config-invalid:hpSwapThreshold/attackRange");

        session.StateFile ??= new CombatStateFile(statePath);
        session.Table ??= new CombatDecisionTable(args.Options);
        var table = session.Table;

        ctx.Log.Info(
            $"combat start state={statePath} range={args.Options.AttackRangeMeters:F1}m " +
            $"hpSwap={args.Options.HpSwapThreshold:F2} maxDuration={args.MaxDurationMs:F0}ms");

        var startedAt = Clock.NowTicks();
        long enemyGoneSince = 0;
        var lastLine = string.Empty;
        var rounds = 0;
        var presses = 0;
        var swaps = 0;
        var idleRounds = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await ctx.Pause.WaitIfPausedAsync(ct).ConfigureAwait(false);

            if (ctx.Interruption is { IsClosed: true })
            {
                enemyGoneSince = 0;
                await Task.Delay(args.DelayMs, ct).ConfigureAwait(false);
                continue;
            }

            CombatSnapshot? snapshot;
            try
            {
                snapshot = session.StateFile.Read();
            }
            catch (FormatException ex)
            {
                return ActionResult.Fail($"state-invalid:{ex.Message}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return ActionResult.Fail($"state-missing:{statePath}");
            }

            if (snapshot is null) return ActionResult.Fail($"state-missing:{statePath}");

            var elapsedMs = Clock.TicksToMs(Clock.NowTicks() - startedAt);
            var nowSeconds = elapsedMs / 1000.0;
            rounds++;

            var input = snapshot.ToInput(nowSeconds);
            var decision = table.Decide(input);

            if (decision.Action == CombatAction.None)
            {
                idleRounds++;
                if (decision.Reason == CombatReasons.EnemyMissing)
                {
                    enemyGoneSince = enemyGoneSince == 0 ? Environment.TickCount64 : enemyGoneSince;
                    if (Environment.TickCount64 - enemyGoneSince > args.EnemyTimeoutMs)
                    {
                        ctx.ReportStep("combat.failed", TaskRunStatus.Failed, CombatReasons.EnemyMissing);
                        return ActionResult.Fail(CombatReasons.EnemyMissing);
                    }
                }
                else
                {
                    enemyGoneSince = 0;
                }
            }
            else
            {
                enemyGoneSince = 0;
                if (decision.Action == CombatAction.Swap)
                {
                    swaps++;
                    ctx.ReportStep("combat.swap", TaskRunStatus.Running, decision.Reason);
                }
                else
                {
                    presses++;
                    ctx.ReportStep($"combat.press.{decision.Key}", TaskRunStatus.Running, decision.Reason);
                }
            }

            // 理由变化才落一条：战斗帧率下逐帧写会把日志刷爆。
            var line = $"{decision.Action}/{decision.Reason}/{decision.Key}";
            if (line != lastLine)
            {
                lastLine = line;
                ctx.Log.Info(
                    $"combat {line} slot={decision.Slot} swap={decision.SwapCharacter} " +
                    $"distance={input.DistanceMeters:F1}m hp={input.HpPercent:F2} break={input.BreakGauge:F2}");
            }

            if (elapsedMs >= args.MaxDurationMs)
            {
                var summary =
                    $"rounds={rounds} presses={presses} swaps={swaps} idle={idleRounds} " +
                    $"hpSwap={args.Options.HpSwapThreshold:F2} range={args.Options.AttackRangeMeters:F1}m";
                ctx.Checkpoint("combat.summary", summary);
                ctx.Log.Info($"combat done {summary}");
                return ActionResult.Success;
            }

            await Task.Delay(args.DelayMs, ct).ConfigureAwait(false);
        }
    }

    private static bool optionValid(CombatOptions options) =>
        options.HpSwapThreshold is > 0 and <= 1 && options.AttackRangeMeters > 0;
}

/// <summary>一次任务运行内跨 attempt 复用的东西：状态源与决策表各建一次。</summary>
internal sealed class CombatSession
{
    public CombatStateFile? StateFile { get; set; }

    public CombatDecisionTable? Table { get; set; }
}

/// <summary>
/// 战斗状态文件。按修改时间缓存：文件没变就不重复解析（120ms 一轮，读一次几毫秒是白烧）。
/// 真机状态源到位后只要换掉这里的 <see cref="Read"/>，决策表与模块循环一行不用动。
/// </summary>
internal sealed class CombatStateFile(string path)
{
    private DateTime _stamp;
    private CombatSnapshot? _snapshot;

    public string Path { get; } = path;

    public CombatSnapshot? Read()
    {
        var info = new FileInfo(Path);
        if (!info.Exists) return null;
        if (_snapshot is null || info.LastWriteTimeUtc != _stamp)
        {
            _stamp = info.LastWriteTimeUtc;
            _snapshot = CombatSnapshot.Load(Path);
        }

        return _snapshot;
    }
}

/// <summary>参数解析单独一处：默认值就是产品默认值，测试只覆盖需要改的那几个。</summary>
internal sealed record CombatArgs(
    CombatOptions Options,
    string? StatePath,
    int DelayMs,
    int EnemyTimeoutMs,
    double MaxDurationMs,
    TimeSpan Timeout)
{
    public static CombatArgs Parse(JsonNode? args)
    {
        var options = new CombatOptions
        {
            // 阈值既收比例（0.3）也收百分数（30）：写成 30 时按百分数理解。
            HpSwapThreshold = Ratio(args, "hpSwapThreshold") ?? 0.30,
            AttackRangeMeters = Double(args, "attackRange") ?? 20.0,
            BreakFullGauge = Double(args, "breakFull") ?? 1.0,
        };

        var maxDurationMs = Math.Clamp(Double(args, "maxDurationMs") ?? 60_000, 1000, 6 * 3_600_000.0);
        var timeoutMs = Math.Clamp(Double(args, "timeoutMs") ?? maxDurationMs + 30_000, 5_000, 1_800_000.0);
        return new CombatArgs(
            options,
            Text(args, "stateFile"),
            Math.Clamp(Int(args, "delayMs") ?? 120, 10, 5000),
            Math.Clamp(Int(args, "enemyTimeoutMs") ?? 30_000, 1000, 600_000),
            maxDurationMs,
            TimeSpan.FromMilliseconds(timeoutMs));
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

    private static double? Ratio(JsonNode? args, string key)
    {
        if (Double(args, key) is not { } value) return null;
        return value > 1 ? value / 100.0 : value;
    }
}
