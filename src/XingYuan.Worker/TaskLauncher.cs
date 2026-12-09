using System.Text.Json.Nodes;
using XingYuan.Core;
using XingYuan.Core.Input;
using XingYuan.Core.Ipc;
using XingYuan.Core.Logging;
using XingYuan.Core.Storage;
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
internal sealed class TaskLauncher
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

    private nint _gameHandle;
    private RectI _lastLoggedRect;
    private CancellationTokenSource? _runCts;
    /// <summary>本次运行的所有权代次：Stop / F10 会推进代次，晚到的收尾据此放弃写状态（见 RunOwnership）。</summary>
    private long _runEpoch;
    private TaskOutcome? _lastOutcome;
    private string? _currentTask;

    public TaskLauncher(
        AgentLog log,
        CaptureSwitcher switcher,
        CaptureController capture,
        TaskRunner runner,
        TaskCatalog catalog,
        IRunStore store,
        InputArbiter input,
        WorkerState state,
        PauseToken pause,
        RunOwnership ownership)
    {
        _log = log;
        _switcher = switcher;
        _capture = capture;
        _runner = runner;
        _catalog = catalog;
        _store = store;
        _input = input;
        _state = state;
        _pause = pause;
        _ownership = ownership;

        // 输入守门：每次发键/点击前确认目标窗口仍在前台且客户区几何没变。
        // 不做这一步，游戏失焦时点击会落到桌面/别的窗口上（本机实测能点开开始菜单）。
        _input.Preflight = PreflightInput;
    }

    public nint GameHandle => _gameHandle;

    public TaskOutcome? LastOutcome => _lastOutcome;

    public string? CurrentTask => _currentTask;

    /// <summary>
    /// StartTask 的全部前置检查与启动动作。返回失败时状态已回滚到 idle，
    /// 调用方只管把回包写回去，不用再操心清理。
    /// </summary>
    public WireMessage Start(WireMessage command)
    {
        var taskId = command.Data?["taskId"]?.GetValue<string>() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(taskId))
        {
            // 以前这里是 `?? "capture.smoke"`：客户端漏传 taskId 会悄悄跑采集冒烟并报成功。
            return WireMessage.Reply(command.RequestId, false, "task-id-missing");
        }

        if (!_catalog.Contains(taskId))
        {
            // 拼错的 id 必须明确拒绝：以前落到 `_ => CaptureSmokeTask(taskId)`，
            // 任务名拼错照样报成功，台账记的还是错的名字（0-8 现象 A）。
            // 拒绝也留台账：日志会被轮转，台账不会——"为什么昨晚没跑起来"能直接查到。
            var rejectedRunId = $"{DateTime.Now:yyyyMMdd-HHmmss}-{taskId}-rejected";
            _store.RunStarted(taskId, rejectedRunId);
            _store.RunFinished(rejectedRunId, TaskRunStatus.Failed, $"unknown-task:{taskId}");
            _log.Warn($"start rejected: unknown-task:{taskId}（已注册：{string.Join(", ", _catalog.Ids)}）");
            return WireMessage.Reply(command.RequestId, false, $"unknown-task:{taskId}");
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
        _log.Info($"game window 0x{handle:X} title='{GameWindowFinder.Title(handle)}'");

        if (!_capture.TryBuildOptions(command, out var options, out var configError))
        {
            _state.Set(WorkerState.Idle);
            _log.Warn($"start failed: config-invalid:{configError}");
            return WireMessage.Reply(command.RequestId, false, $"config-invalid:{configError}");
        }

        if (!_capture.StartCapture(handle, options, out var startReason))
        {
            _state.Set(WorkerState.Idle);
            _log.Warn($"capture start failed: {startReason}");
            return WireMessage.Reply(command.RequestId, false, $"capture failed: {startReason}");
        }

        // 宽高比自检：所有 ROI 都按 16:9 参考系写死，非 16:9 时“识别框对、点击偏”。
        _lastLoggedRect = _capture.CheckAspect();

        var runId = $"{DateTime.Now:yyyyMMdd-HHmmss}-{taskId}";
        var ctx = new TaskContext(
            runId, _switcher.Current, _input, _store, _log, () => PositionSnapshot.Unknown, _pause);

        // 建图必须在置 running 之前：Build 是模块代码，抛异常时如果状态已经是 running，
        // 下面的 Task.Run 还没起来，没有任何 finally 会把状态复位——后续 StartTask 会永久 busy。
        TaskGraph graph;
        try
        {
            if (!_catalog.TryBuild(taskId, ctx, command.Data, out graph))
            {
                // Contains 已经拦过一遍，这里只兜“建图瞬间注册表变了”的意外，绝不再退回某个默认任务。
                _state.Set(WorkerState.Idle);
                return WireMessage.Reply(command.RequestId, false, $"unknown-task:{taskId}");
            }
        }
        catch (Exception ex)
        {
            _state.Set(WorkerState.Idle);
            _log.Error($"任务建图异常（{taskId}）：{ex}");
            return WireMessage.Reply(command.RequestId, false, $"task-build-failed:{ex.Message}");
        }

        _state.Set(WorkerState.Running);
        _currentTask = taskId;
        // 每跑一次开一代所有权：Stop / F10 会推进代次，这次运行的 finally 就不再有资格写状态字。
        _runEpoch = _ownership.Begin();
        // CTS 交回本次运行的 finally 释放：Stop 之后马上再 StartTask 时，旧运行可能还在解栈，
        // 这时 Dispose 会让它下一次 CreateLinkedTokenSource 抛 ObjectDisposedException。
        var runCts = new CancellationTokenSource();
        _runCts = runCts;
        var ct = runCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                var outcome = await _runner.RunAsync(graph, ctx, ct).ConfigureAwait(false);
                _lastOutcome = outcome;
                _log.Info($"run finished: {outcome.Status} {outcome.Reason}");
            }
            catch (Exception ex)
            {
                // 运行器自身抛异常（例如内存耗尽）时，如果不在这里兜底，
                // _currentTask 会永远挂着、State 卡在 running，后续 StartTask 全部 busy。
                _log.Error($"任务线程异常：{ex}");
            }
            finally
            {
                _currentTask = null;
                // 只有仍持有这一代时才写状态：Stop 之后紧接着开的新任务不能被这次收尾改回 idle。
                _ownership.TryEnd(_runEpoch, () => _state.Set(WorkerState.Settle(_pause.IsPaused)));
                try { runCts.Dispose(); } catch (ObjectDisposedException) { /* 已被 Cancel 抢用 */ }
            }
        }, ct);

        return WireMessage.Reply(command.RequestId, true, null, new JsonObject { ["taskId"] = taskId });
    }

    /// <summary>取消在跑的任务（Stop / F10 / 关机）。</summary>
    public void CancelRun()
    {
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
    /// 输入守门：目标窗口还在前台、客户区几何没变才放行。
    /// 拦下时一律先把已按下的键抬起来——失焦后游戏还在收“W 按住”是最典型的一类 bug。
    /// </summary>
    private (bool Ok, string Reason) PreflightInput()
    {
        var frames = _switcher.Current;
        if (_gameHandle == 0 || !Win32.IsWindow(_gameHandle))
        {
            _input.ReleaseAllInputs();
            return (false, "window-gone");
        }

        if (!GameWindowFinder.IsForeground(_gameHandle))
        {
            _input.ReleaseAllInputs();
            return (false, "not-foreground");
        }

        if (!GameWindowFinder.TryGetClientRect(_gameHandle, out var rect) || rect != frames.ClientRect)
        {
            _input.ReleaseAllInputs();
            // 几何变化是“点击莫名偏了”的头号原因，但这条以前一句日志都不留，
            // 出事时只能靠猜。只在“变化”那一刻记一条（同一个矩形不会重复刷屏）。
            if (rect != _lastLoggedRect)
            {
                _log.Warn($"geometry changed: {_lastLoggedRect} → {rect}（按下全部抬起，输入被拦）");
                _lastLoggedRect = rect;
            }

            return (false, "geometry-changed");
        }

        return (true, "ok");
    }

    /// <summary>解析目标窗口：优先命令里给的 hwnd（自测与现场排查靠它），否则按进程名/标题找。</summary>
    private static nint ResolveWindow(WireMessage command)
    {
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
