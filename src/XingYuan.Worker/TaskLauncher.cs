using System.Text.Json.Nodes;
using XingYuan.Core;
using XingYuan.Core.Input;
using XingYuan.Core.Ipc;
using XingYuan.Core.Logging;
using XingYuan.Core.Storage;
using XingYuan.Core.Replay;
using XingYuan.Core.Vision;
using XingYuan.Core.Tasks;
using XingYuan.Worker.Native;

namespace XingYuan.Worker;

/// <summary>
/// 一次 <c>StartTask</c> 的启动与收尾：解析目标窗口、建采集、按注册表建图、起运行线程，
/// 以及运行期共用的输入守门。
///
/// 从 WorkerHost 搬出来是因为它属于“任务启动”而不是“连接分发”：宿主只按注册表查表，
/// 到底从哪张图跑、跑完怎么收尾，都在这里。状态字仍由 <see cref="WorkerState"/> 统一持有，
/// 所以“谁在什么时候改了状态”只在一处可读。
/// </summary>
internal sealed partial class TaskLauncher
{
    private readonly AgentLog _log;
    private readonly CaptureSwitcher _switcher;
    private readonly CaptureController _capture;
    private readonly TaskRunner _runner;
    private readonly TaskCatalog _catalog;
    private readonly IRunStore _store;
    private readonly InputArbiter _input;
    private readonly WorkerState _state;
    private readonly PauseToken _pause;
    private readonly RunOwnership _ownership;
    private readonly InterruptionGate? _interruption;
    private readonly Func<SceneObservation?>? _observation;
    private readonly Func<PositionSnapshot> _position;
    private readonly IRunLedgerStore _rawStore;
    private readonly TaskChainRunner _chain;
    /// <summary>Worker 的数据目录（日常台账落在它下面）。测试可注入，没注入时模块回落到程序目录。</summary>
    private readonly string? _dataDirectory;

    private nint _gameHandle;
    private RectI _lastLoggedRect;
    private CancellationTokenSource? _runCts;
    /// <summary>本次运行的 Task：Stop 要等它真正收摊，而不是只登记取消。</summary>
    private Task? _runTask;
    private TaskOutcome? _lastOutcome;
    private string? _currentTask;
    /// <summary>最近一次续跑的来源台账（清空任务名不清它：App 要看到“这次是续的”）。</summary>
    private string? _resumeFrom;
    private static int _runSeq;
    /// <summary>App 指定的游戏窗口（SetGameWindow，0 = 未指定）：窗口解析时优先于自动查找。</summary>
    private nint _overrideHwnd;
    /// <summary>覆盖窗口的标题（快照展示用）。</summary>
    private string _overrideTitle = string.Empty;

    public TaskLauncher(
        AgentLog log,
        CaptureSwitcher switcher,
        CaptureController capture,
        TaskRunner runner,
        TaskCatalog catalog,
        IRunStore store,
        IRunLedgerStore rawStore,
        InputArbiter input,
        WorkerState state,
        PauseToken pause,
        RunOwnership ownership,
        InterruptionGate? interruption,
        Func<SceneObservation?>? observation = null,
        Func<PositionSnapshot>? position = null,
        string? dataDirectory = null)
    {
        _log = log;
        _switcher = switcher;
        _capture = capture;
        _runner = runner;
        _catalog = catalog;
        _store = store;
        _rawStore = rawStore;
        _chain = new TaskChainRunner(log);
        _input = input;
        _state = state;
        _pause = pause;
        _ownership = ownership;
        _interruption = interruption;
        _observation = observation;
        _position = position ?? (() => PositionSnapshot.Unknown);
        _dataDirectory = dataDirectory;

        // 输入守门：每次发键/点击前确认目标窗口仍在前台且客户区几何没变。
        // 不做这一步，游戏失焦时点击会落到桌面/别的窗口上（本机实测能点开开始菜单）。
        _input.Preflight = PreflightInput;
    }

    public nint GameHandle => _gameHandle;

    /// <summary>
    /// App 通过 SetGameWindow 明确指定的窗口（0 = 清除覆盖，回到自动查找）。
    /// 由 WorkerHost 校验 IsWindow 与进程名之后调用；解析窗口时它优先于自动评分。
    /// </summary>
    public void SetGameWindowOverride(nint hwnd, string title)
    {
        _overrideHwnd = hwnd;
        _overrideTitle = title ?? string.Empty;
        if (hwnd != 0) _log.Info($"game window override: 0x{hwnd:X} title='{_overrideTitle}'");
        else _log.Info("game window override cleared");
    }

    /// <summary>当前生效的窗口覆盖（快照展示用）；未指定时为 null。</summary>
    public (nint Hwnd, string Title)? WindowOverride =>
        _overrideHwnd != 0 ? (_overrideHwnd, _overrideTitle) : null;

    public TaskOutcome? LastOutcome => _lastOutcome;

    public string? CurrentTask => _currentTask;

    /// <summary>一条龙进度（跑过链之后才有；单任务恒为 null）。</summary>
    public ChainProgress? Chain => _chain.Current;

    /// <summary>本次运行从哪份台账续的（没续跑时为 null），供 QueryState 的 resumeFrom 用。</summary>
    public string? ResumeFrom => _resumeFrom;

    /// <summary>这个任务支不支持中间续跑（口径同注册表；可续列表与续跑守门共用）。</summary>
    public bool SupportsResume(string? taskId) => _catalog.SupportsResume(taskId);

    /// <summary>
    /// StartTask 的全部前置检查与启动动作。返回失败时状态已回滚到 idle，
    /// 调用方只管把回包写回去，不用再操心清理。
    /// </summary>
    public WireMessage Start(WireMessage command)
    {
        var taskId = command.Data?["taskId"]?.GetValue<string>() ?? string.Empty;

        // 一条龙：有 chain 就按段跑。单任务只是“段数为 1 的链”，后面只有一条执行路径，
        // 免得串行逻辑写两遍再慢慢跑偏。
        if (!TaskChainParser.TryParse(command.Data?["chain"], out var chain, out var chainError))
        {
            return WireMessage.Reply(command.RequestId, false, $"chain-invalid:{chainError}");
        }

        var onFail = ChainFailPolicy.Stop;
        if (command.Data?["onFail"]?.ToString() is { Length: > 0 } onFailText
            && !Enum.TryParse(onFailText, ignoreCase: true, out onFail))
        {
            return WireMessage.Reply(command.RequestId, false, $"onFail-invalid:{onFailText}");
        }

        IReadOnlyList<TaskChainStep> steps = chain.Count > 0
            ? chain
            : new[] { new TaskChainStep(taskId, command.Data) };
        if (steps[0].TaskId.Length == 0)
        {
            // 以前这里是 `?? "capture.smoke"`：客户端漏传 taskId 会悄悄跑采集冒烟并报成功。
            return WireMessage.Reply(command.RequestId, false, "task-id-missing");
        }

        // 拼错的 id 必须明确拒绝：以前落到 `_ => CaptureSmokeTask(taskId)`，
        // 任务名拼错照样报成功，台账记的还是错的名字（0-8 现象 A）。
        // 拒绝也留台账：日志会被轮转，台账不会——"为什么昨晚没跑起来"能直接查到。
        var unknown = steps.FirstOrDefault(s => !_catalog.Contains(s.TaskId));
        if (unknown is not null)
        {
            var rejectedRunId = $"{NextRunId(unknown.TaskId)}-rejected";
            _store.RunStarted(unknown.TaskId, rejectedRunId);
            _store.RunFinished(rejectedRunId, TaskRunStatus.Failed, $"unknown-task:{unknown.TaskId}");
            _log.Warn($"start rejected: unknown-task:{unknown.TaskId}（已注册：{string.Join(", ", _catalog.Ids)}）");
            return WireMessage.Reply(command.RequestId, false, $"unknown-task:{unknown.TaskId}");
        }

        // 续跑守门：声明“不支持中间续跑”的实时任务（拾取 / 剧情跳过）必须在动状态之前拒绝。
        // 放在 TryTransition 之前：拒绝后状态一个字都不改，采集也不会被重建（界面计划第十节第二条）。
        var requestedResumeFrom = command.Data?["resumeFrom"]?.ToString();
        if (!string.IsNullOrWhiteSpace(requestedResumeFrom))
        {
            var blocked = steps.FirstOrDefault(s => !_catalog.SupportsResume(s.TaskId));
            if (blocked is not null)
            {
                _log.Warn($"start rejected: resume-unavailable:not-resumable（{blocked.TaskId}）");
                return WireMessage.Reply(command.RequestId, false, "resume-unavailable:not-resumable");
            }
        }

        // 脏后端守门：假后端残留（只在收尾超时/断连这类极端路径之后才可能出现）必须明确拒绝，
        // 否则新任务会把输入全部打进假后端，还能跑完并报成功。
        if (_input.Backend is FakeInputBackend)
        {
            var dirtyRunId = $"{NextRunId(steps[0].TaskId)}-dirty";
            _store.RunStarted(steps[0].TaskId, dirtyRunId);
            _store.RunFinished(dirtyRunId, TaskRunStatus.Failed, "input-backend-dirty:fake");
            _log.Error("start rejected: input-backend-dirty:fake（输入后端仍是回放的假后端，需重启 Worker 才能彻底恢复）");
            return WireMessage.Reply(command.RequestId, false, "input-backend-dirty:fake");
        }

        if (!_state.TryTransition(WorkerState.Idle, WorkerState.Starting, out var busy))
        {
            return WireMessage.Reply(command.RequestId, false, $"busy: {busy}");
        }

        var handle = ResolveWindow(command);
        if (handle == 0)
        {
            _state.Set(WorkerState.Idle);
            _log.Warn("start failed: window-not-found");
            return WireMessage.Reply(command.RequestId, false, "window-not-found");
        }

        _gameHandle = handle;
        _log.Info($"game window 0x{handle:X} title='{GameWindowFinder.Title(handle)}'{(handle == _overrideHwnd && handle != 0 ? "（App 指定）" : string.Empty)}");

        if (!_capture.TryBuildOptions(command, out var options, out var configError))
        {
            _state.Set(WorkerState.Idle);
            _log.Warn($"start failed: config-invalid:{configError}");
            return WireMessage.Reply(command.RequestId, false, $"config-invalid:{configError}");
        }

        // 续跑前置校验前移到建采集之前（P1-01）：链式续跑不支持、台账读不出来这两类拒绝，
        // 不该先把已经空闲的帧源换掉。建图那一半留给下面的 probe——回放模块要读本次帧源。
        var resumeFrom = command.Data?["resumeFrom"]?.ToString();
        RunLedger? resumeLedger = null;
        if (!string.IsNullOrWhiteSpace(resumeFrom))
        {
            if (steps.Count > 1)
            {
                // 链断在第 N 段从那段续：本期不做（段内续跑就够了），明确拒绝而不是悄悄从头跑。
                _state.Set(WorkerState.Idle);
                return WireMessage.Reply(command.RequestId, false, "resume-unavailable:chain");
            }

            if (!LaunchStep.TryLoadResumeLedger(_rawStore, resumeFrom, out resumeLedger, out var ledgerError))
            {
                _state.Set(WorkerState.Idle);
                _log.Warn($"start rejected: {ledgerError}");
                return WireMessage.Reply(command.RequestId, false, ledgerError!);
            }
        }

        if (!_capture.StartCapture(handle, options, out var startReason))
        {
            _state.Set(WorkerState.Idle);
            _log.Warn($"capture start failed: {startReason}");
            return WireMessage.Reply(command.RequestId, false, $"capture failed: {startReason}");
        }

        // 宽高比自检：所有 ROI 都按 16:9 参考系写死，非 16:9 时“识别框对、点击偏”。
        _lastLoggedRect = _capture.CheckAspect();

        // 每段一个 runId：见 NewContext 的注释（ctx 被闭包，不能跨段复用）。
        var runIds = steps.Select(s => NextRunId(s.TaskId)).ToArray();

        // 第一段先试建一次图：Build 是模块代码，抛异常时如果状态已经是 running，
        // 下面的 Task.Run 还没起来，没有任何 finally 会把状态复位——之后 StartTask 会永久 busy。
        // 建图确实要读本次帧源（ReplayModule），所以只能排在 StartCapture 之后；
        // 但失败时这份刚建起来的采集必须回收，否则「拒绝一次启动」还留着一份没人用的采集（P1-01）。
        var probeCtx = NewContext(runIds[0], null);
        if (!LaunchStep.TryBuild(_catalog, _log, steps[0], probeCtx, out var probeGraph, out var buildError))
        {
            ReclaimCapture();
            _state.Set(WorkerState.Idle);
            return WireMessage.Reply(command.RequestId, false, buildError!);
        }

        ResumePlan? resume = null;
        if (resumeLedger is not null)
        {
            if (!LaunchStep.TryPlanResume(probeGraph, resumeLedger, out resume, out var resumeError))
            {
                ReclaimCapture();
                _state.Set(WorkerState.Idle);
                _log.Warn($"start rejected: {resumeError}");
                return WireMessage.Reply(command.RequestId, false, resumeError!);
            }

            _log.Info($"续跑：from={resume!.ResumeFromRunId} 跳过 {resume.DoneSteps} 步");
        }

        _state.Set(WorkerState.Running);
        _currentTask = steps[0].TaskId;
        _resumeFrom = resume?.ResumeFromRunId;
        // 每跑一次开一代所有权：Stop / F10 会推进代次，这次运行的 finally 就不再有资格写状态字。
        // 代次快照必须是局部的：用字段的话，Stop 之后立刻开的新任务会把字段推前，
        // 旧运行晚到的收尾就会拿新代次通过 TryEnd，反过来清掉新任务的状态与名字。
        var epoch = _ownership.Begin();
        // CTS 交回本次运行的 finally 释放：Stop 之后马上再 StartTask 时，旧运行可能还在解栈，
        // 这时 Dispose 会让它下一次 CreateLinkedTokenSource 抛 ObjectDisposedException。
        var runCts = new CancellationTokenSource();
        _runCts = runCts;
        var ct = runCts.Token;

        var runTask = Task.Run(async () =>
        {
            try
            {
                var plan = resume;

                async Task<TaskOutcome> RunStepAsync(TaskChainStep step, int index, CancellationToken token)
                {
                    // 段前等暂停：暂停期间不开新段，否则一次“暂停”会把整条链跑完。
                    await _pause.WaitIfPausedAsync(token).ConfigureAwait(false);
                    var stepCtx = NewContext(runIds[index], index == 0 ? plan : null);
                    if (!LaunchStep.TryBuild(_catalog, _log, step, stepCtx, out var graph, out var error))
                    {
                        return new TaskOutcome(runIds[index], step.TaskId, TaskRunStatus.Failed, error, TimeSpan.Zero);
                    }

                    // 不可逆步骤逐条 fsync：崩溃重放窗口从 31 步压到 0（1-3 方案 §2.6）。
                    var strict = graph.Options?.HasIrreversibleSteps == true;
                    if (strict) _rawStore.SetStrictFsync(runIds[index]);
                    _currentTask = step.TaskId;
                    try
                    {
                        return await _runner.RunAsync(graph, stepCtx, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        // 任务在写第一行之前就被拒（另一个任务正在跑 / 输入被占）走不到 RunFinished，
                        // 不显式放开就会把整个进程钉在逐条 fsync 上。已收尾的这次是空操作。
                        if (strict) _rawStore.ClearStrictFsync(runIds[index]);
                    }
                }

                var result = await _chain.RunAsync(steps, onFail, RunStepAsync, ct).ConfigureAwait(false);
                // lastTask / lastStatus / lastReason 沿用“最后一段的结论”：单任务时就是它自己，
                // 一条龙时是最后实际跑的那段——既有断言（pause-task、replay.stop）口径不变。
                var last = result.Steps.Count > 0 ? result.Steps[^1] : null;
                _lastOutcome = new TaskOutcome(
                    last?.RunId ?? runIds[0],
                    last?.TaskId ?? steps[0].TaskId,
                    last?.Status ?? TaskRunStatus.Canceled,
                    steps.Count == 1 ? last?.Reason : result.LastReason ?? last?.Reason,
                    last?.Elapsed ?? TimeSpan.Zero);
                _log.Info($"run finished: {result.Status} {result.LastReason}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 入队瞬间就被 Stop / F10 取消：这不是异常，别刷 ERROR。
                // （Task.Run 去掉了 ct，委托必定执行，取消由 RunAsync 的首个令牌检查接手。）
            }
            catch (Exception ex)
            {
                // 运行器自身抛异常（例如内存耗尽）时，如果不在这里兜底，
                // 状态会永远卡在 running，后续 StartTask 全部 busy。
                _log.Error($"任务线程异常：{ex}");
            }
            finally
            {
                // 收尾与「清空当前任务名」一起提交：Stop 之后紧接着开的那个任务，
                // 名字不能被这次晚到的收尾抹掉（0-8 整改 §1.3）。
                _ownership.TryEnd(epoch, () =>
                {
                    _currentTask = null;
                    _state.Set(WorkerState.Settle(_pause.IsPaused));
                });
                try { runCts.Dispose(); } catch (ObjectDisposedException) { /* 已被 Cancel 抢用 */ }
            }
        });

        // 记下这次运行的 Task：Stop 要等它真正收摊（见 CancelAndWaitAsync）。
        _runTask = runTask;

        var reply = new JsonObject
        {
            ["taskId"] = steps[0].TaskId,
            ["runId"] = runIds[0],
            ["chainLength"] = steps.Count,
        };
        if (resume is not null) reply["resumedFrom"] = resume.ResumeFromRunId;
        return WireMessage.Reply(command.RequestId, true, null, reply);
    }

    /// <summary>
    /// 启动后半段（建图 / 续跑计划）被拒时回收本次刚建起来的采集：
    /// <see cref="CaptureController.Teardown"/> 会换成空实现，查询与界面照常能跑，
    /// 但不会再留一份没人用的帧源挂着（P1-01）。
    /// </summary>
    private void ReclaimCapture()
    {
        _capture.Teardown();
        _lastLoggedRect = default;
        _log.Warn("start rejected: capture reclaimed");
    }

    private TaskContext NewContext(string runId, ResumePlan? plan) => new(
        runId, _switcher.Current, _input, _store, _log, _position, _pause,
        _interruption, _observation, plan, _dataDirectory);

    /// <summary>
    /// 生成 runId。秒级精度不够：同一秒里同任务连开两次（一条龙里很常见）会写进同一份台账，
    /// 而台账的写入器是按 runId 索引的——加了进程内单调序号才真正唯一。
    /// </summary>
    internal static string NextRunId(string taskId) =>
        $"{DateTime.Now:yyyyMMdd-HHmmss}-{taskId}-{Interlocked.Increment(ref _runSeq)}";

    /// <summary>取消在跑的任务（Stop / F10 / 关机）。</summary>
    public void CancelRun()
    {
        // 停止接管的那一方负责清空任务名：晚到的运行收尾即使提交成功，也不会再把它写回去。
        _currentTask = null;
        try
        {
            _runCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 任务刚好自己收完尾把 CTS 释放了：没有在跑的运行，取消是空操作。
        }
    }

    /// <summary>
    /// 取消在跑的任务并等它真正收摊，上限 <paramref name="budget"/>。
    /// 返回的 Task 在创建时就已同步调用 <see cref="CancelRun"/>：调用方可以「先发起、再做别的收尾、最后才等」。
    /// </summary>
    public async Task<SettleResult> CancelAndWaitAsync(TimeSpan budget)
    {
        var pending = _currentTask; // CancelRun 会清空它，先记下来当「谁没收完」
        CancelRun();
        var task = _runTask;
        if (task is null || task.IsCompleted) return new SettleResult(true, 0, null);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        // 同 LongCommandDispatcher：可取消定时器 + 边界复核，既不悬挂定时器，也不把已收尾误判成超时。
        using var deadline = new CancellationTokenSource();
        var expired = await Task.WhenAny(task, Task.Delay(budget, deadline.Token)).ConfigureAwait(false) != task;
        deadline.Cancel();
        if (expired && !task.IsCompleted)
        {
            return new SettleResult(false, (int)watch.ElapsedMilliseconds, pending);
        }

        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // 运行线程自己会把异常记进日志，这里只关心「有没有结束」。
        }

        return new SettleResult(true, (int)watch.ElapsedMilliseconds, null);
    }

    /// <summary>解析目标窗口：优先 App 明确指定的窗口（SetGameWindow 的覆盖），其次命令里的 hwnd，最后按进程名/标题找。</summary>
    private nint ResolveWindow(WireMessage command)
    {
        // App 明确指定的窗口最优先：失效（IsWindow=false）才落回命令参数与自动查找。
        if (_overrideHwnd != 0 && Win32.IsWindow(_overrideHwnd)) return _overrideHwnd;

        var raw = command.Data?["hwnd"]?.ToString();
        if (!string.IsNullOrWhiteSpace(raw))
        {
            // 十六进制必须带 0x；不带前缀的先按十进制解析，失败再按十六进制兜一层，
            // 免得有人贴了十进制句柄被当成 hex 用（那会指向别的窗口）。
            var text = raw.Trim();
            nint parsed = 0;
            var ok = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? nint.TryParse(text[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out parsed)
                : nint.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out parsed)
                  || nint.TryParse(text, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out parsed);
            if (ok && parsed != 0 && Win32.IsWindow(parsed))
            {
                return parsed;
            }
        }

        var (handle, _) = GameWindowFinder.Find();
        return handle;
    }
}
