using System.IO.Pipes;
using System.Text.Json.Nodes;
using System.Threading;
using XingYuan.Core.Capture;
using XingYuan.Core.Input;
using XingYuan.Core.Ipc;
using XingYuan.Core.Logging;
using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;
using XingYuan.Worker.Native;

namespace XingYuan.Worker;

/// <summary>
/// Worker 宿主：把采集、输入、任务、日志、IPC 串起来。
/// 它只做“执行”，不做界面；App 通过命名管道控制它，崩溃时 App 重启它即可。
/// </summary>
internal sealed class WorkerHost
{
    private readonly AgentLog _log;
    private readonly JsonlRunStore _store;
    private readonly TaskRunner _runner;
    private readonly IFrameSource _frames;
    private readonly InputArbiter _input;
    private readonly CancellationTokenSource _shutdown = new();

    private readonly object _stateGate = new();
    private string _state = "idle";
    private nint _gameHandle;
    private CancellationTokenSource? _runCts;
    private TaskOutcome? _lastOutcome;

    public WorkerHost(AgentLog log, string dataDirectory)
    {
        _log = log;
        _store = new JsonlRunStore(Path.Combine(dataDirectory, "runs"));
        _runner = new TaskRunner(log);
        _frames = new BitBltFrameSource();
        _input = new InputArbiter(new SendInputBackend());
        // 输入守门：每次发键/点击前确认目标窗口仍在前台且客户区几何没变。
        // 不做这一步，游戏失焦时点击会落到桌面/别的窗口上（本机实测能点开开始菜单）。
        _input.Preflight = () =>
        {
            if (_gameHandle == 0 || !Win32.IsWindow(_gameHandle))
            {
                return (false, "window-gone");
            }

            if (!GameWindowFinder.IsForeground(_gameHandle))
            {
                return (false, "not-foreground");
            }

            if (!GameWindowFinder.TryGetClientRect(_gameHandle, out var rect) || rect != _frames.ClientRect)
            {
                return (false, "geometry-changed");
            }

            return (true, "ok");
        };
    }

    public string State
    {
        get { lock (_stateGate) return _state; }
        private set { lock (_stateGate) _state = value; }
    }

    public async Task ServeAsync(string pipeName)
    {
        _log.Info($"worker listening on pipe {pipeName}");
        while (!_shutdown.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(_shutdown.Token).ConfigureAwait(false);
                _log.Info("app connected");
                _ = Task.Run(() => HandleConnectionAsync(server), _shutdown.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.Error($"pipe server error: {ex.Message}");
                server?.Dispose();
                await Task.Delay(500, _shutdown.Token).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream stream)
    {
        await using (stream)
        {
            try
            {
                await PipeFraming.WriteAsync(stream, WireMessage.Hello(
                    "0.0.1-phase0",
                    Environment.ProcessId,
                    "AzurPromilia.exe"), _shutdown.Token).ConfigureAwait(false);

                // 心跳用独立 CTS 收尾：对运行中的 Task 调 Dispose 会抛
                // “A task may only be disposed if it is in a completion state”（日志里真实出现过）。
                using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                var heartbeat = Task.Run(() => HeartbeatLoopAsync(stream, heartbeatCts.Token));

                while (!_shutdown.IsCancellationRequested && stream.IsConnected)
                {
                    var message = await PipeFraming.ReadAsync(stream, _shutdown.Token).ConfigureAwait(false);
                    if (message is null) break;
                    if (message.Kind != Kinds.Command) continue;

                    var reply = HandleCommand(message);
                    await PipeFraming.WriteAsync(stream, reply, _shutdown.Token).ConfigureAwait(false);
                }

                heartbeatCts.Cancel();
                try
                {
                    await heartbeat.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 正常收尾
                }
                catch (IOException)
                {
                    // 对端已断
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"connection closed: {ex.Message}");
            }
        }

        _log.Info("app disconnected");
    }

    private async Task HeartbeatLoopAsync(NamedPipeServerStream stream, CancellationToken ct)
    {
        while (stream.IsConnected && !ct.IsCancellationRequested)
        {
            try
            {
                var stats = _frames.Snapshot();
                await PipeFraming.WriteAsync(stream,
                    WireMessage.Heartbeat(stats.Fps, stats.DroppedFrames, stats.Mode.ToString(), State),
                    ct).ConfigureAwait(false);
            }
            catch
            {
                return;
            }

            try
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private WireMessage HandleCommand(WireMessage command)
    {
        try
        {
            switch (command.Method)
            {
                case Methods.StartTask:
                    return StartTask(command);
                case Methods.Stop:
                    StopAll();
                    return WireMessage.Reply(command.RequestId, true);
                case Methods.QueryState:
                    return WireMessage.Reply(command.RequestId, true, null, StateJson());
                case Methods.SetConfig:
                    _log.Info("config update accepted (phase0 keeps defaults)");
                    return WireMessage.Reply(command.RequestId, true);
                default:
                    return WireMessage.Reply(command.RequestId, false, $"unknown method {command.Method}");
            }
        }
        catch (Exception ex)
        {
            _log.Error($"command {command.Method} failed: {ex.Message}");
            return WireMessage.Reply(command.RequestId, false, ex.Message);
        }
    }

    private WireMessage StartTask(WireMessage command)
    {
        var taskId = command.Data?["taskId"]?.GetValue<string>() ?? "capture.smoke";
        lock (_stateGate)
        {
            if (_state != "idle")
            {
                return WireMessage.Reply(command.RequestId, false, $"busy: {_state}");
            }

            _state = "starting";
        }

        var (handle, reason) = GameWindowFinder.Find();
        if (handle == 0)
        {
            State = "idle";
            _log.Warn($"start failed: {reason}");
            return WireMessage.Reply(command.RequestId, false, reason);
        }

        _gameHandle = handle;
        _log.Info($"game window 0x{handle:X} title='{GameWindowFinder.Title(handle)}'");

        // 采集模式目前只实现了 BitBlt；WGC 需要打包 Microsoft.Windows.SDK.NET.Ref，Phase 1 再做。
        // 显式拒绝而不是静默忽略，避免上层以为切到了 WGC。
        var requested = command.Data?["captureMode"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(requested)
            && !string.Equals(requested, nameof(CaptureMode.BitBlt), StringComparison.OrdinalIgnoreCase))
        {
            State = "idle";
            _log.Warn($"capture mode '{requested}' 尚未实现，仅支持 BitBlt");
            return WireMessage.Reply(command.RequestId, false, $"capture-mode-unsupported: {requested}");
        }

        _frames.Stop(); // 上一轮可能残留采集线程
        if (!_frames.TryStart(handle, new CaptureOptions { Mode = CaptureMode.BitBlt, TargetFps = 30 }, out var failure))
        {
            State = "idle";
            return WireMessage.Reply(command.RequestId, false, $"capture failed: {failure}");
        }

        // 宽高比自检：所有 ROI 都按 16:9 参考系写死，非 16:9 时“识别框对、点击偏”。
        // Phase 0 先明确告警并把结论放进状态（不拦任务，因为采集冒烟不需要 ROI）；
        // 带 ROI 的业务任务上线时必须改成硬拒绝。
        var started = _frames.ClientRect;
        if (!XingYuan.Core.Vision.Coordinates.IsStandardAspect(started.Width, started.Height))
        {
            _log.Warn($"客户端非 16:9（{started.Width}x{started.Height}），按 1080p 写死的 ROI 会失准，请切 1920x1080/2560x1440 全屏或窗口化 16:9");
        }

        State = "running";
        _runCts = new CancellationTokenSource();
        var ct = _runCts.Token;

        _ = Task.Run(async () =>
        {
            var runId = $"{DateTime.Now:yyyyMMdd-HHmmss}-{taskId}";
            var ctx = new TaskContext(
                runId,
                _frames,
                _input,
                _store,
                _log,
                () => PositionSnapshot.Unknown);

            var graph = CaptureSmokeTask(taskId);
            var outcome = await _runner.RunAsync(graph, ctx, ct).ConfigureAwait(false);
            _lastOutcome = outcome;
            State = "idle";
            _log.Info($"run finished: {outcome.Status} {outcome.Reason}");
        }, ct);

        return WireMessage.Reply(command.RequestId, true, null, new JsonObject { ["taskId"] = taskId });
    }

    /// <summary>Phase 0 的验收任务：确认能拿到新鲜帧、画布尺寸合理、帧不黑。</summary>
    private TaskGraph CaptureSmokeTask(string taskId) => new(
        Id: "capture.smoke",
        Name: "采集与帧健康检查",
        Category: TaskCategory.Utility,
        Root: new SequenceNode("root", new TaskNode[]
        {
            new ActionNode("wait.frame", async (ctx, ct) =>
            {
                var deadline = Environment.TickCount64 + 3000;
                while (Environment.TickCount64 < deadline)
                {
                    using var frame = ctx.TryFrame();
                    if (frame is not null)
                    {
                        if (!FrameHealth.IsUsable(frame, out var whyInitial))
                        {
                            ctx.Log.Warn($"frame unusable: {whyInitial}");
                        }
                        else
                        {
                            ctx.Log.Info($"frame ok {frame.Lease.Meta.Width}x{frame.Lease.Meta.Height} seq={frame.Sequence}");
                            return ActionResult.Success;
                        }
                    }

                    await Task.Delay(100, ct).ConfigureAwait(false);
                }

                return ActionResult.Fail("no-usable-frame-in-3s", needsRecovery: true);
            }, MaxAttempts: 1),
            new ActionNode("capture.stats", (ctx, _) =>
            {
                var stats = ctx.Frames.Snapshot();
                ctx.Log.Info($"capture {stats.Mode} fps={stats.Fps:F1} total={stats.TotalFrames} dropped={stats.DroppedFrames}");
                return Task.FromResult(ActionResult.Success);
            }),
        }));

    private JsonObject StateJson()
    {
        var stats = _frames.Snapshot();
        return new JsonObject
        {
            ["state"] = State,
            ["fps"] = Math.Round(stats.Fps, 1),
            ["dropped"] = stats.DroppedFrames,
            ["captureMode"] = stats.Mode.ToString(),
            ["copyMs"] = Math.Round(stats.CopyMs, 2),
            ["aspectOk"] = XingYuan.Core.Vision.Coordinates.IsStandardAspect(_frames.ClientRect.Width, _frames.ClientRect.Height),
            ["gameHandle"] = $"0x{_gameHandle:X}",
            ["lastTask"] = _lastOutcome?.TaskId,
            ["lastStatus"] = _lastOutcome?.Status.ToString(),
            ["lastReason"] = _lastOutcome?.Reason,
        };
    }

    private void StopAll()
    {
        _runCts?.Cancel();
        _frames.Stop();
        _input.ReleaseAllInputs();
        State = "idle";
        _log.Info("stopped by request; input released");
    }

    /// <summary>F10 紧急停止：只做取消，不做清理以外的事情。</summary>
    public void EmergencyStop()
    {
        _log.Warn("emergency stop (F10)");
        _runCts?.Cancel();
        _input.ReleaseAllInputs();
        _frames.Stop();
        State = "idle";
    }

    public Task ShutdownAsync()
    {
        _shutdown.Cancel();
        _runCts?.Cancel();
        _frames.Dispose();
        _input.ReleaseAllInputs();
        _store.Dispose();
        return Task.CompletedTask;
    }
}

