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

                var heartbeat = Task.Run(() => HeartbeatLoopAsync(stream), _shutdown.Token);

                while (!_shutdown.IsCancellationRequested && stream.IsConnected)
                {
                    var message = await PipeFraming.ReadAsync(stream, _shutdown.Token).ConfigureAwait(false);
                    if (message is null) break;
                    if (message.Kind != Kinds.Command) continue;

                    var reply = HandleCommand(message);
                    await PipeFraming.WriteAsync(stream, reply, _shutdown.Token).ConfigureAwait(false);
                }

                heartbeat.Dispose();
            }
            catch (Exception ex)
            {
                _log.Warn($"connection closed: {ex.Message}");
            }
        }

        _log.Info("app disconnected");
    }

    private async Task HeartbeatLoopAsync(NamedPipeServerStream stream)
    {
        while (stream.IsConnected && !_shutdown.IsCancellationRequested)
        {
            try
            {
                var stats = _frames.Snapshot();
                await PipeFraming.WriteAsync(stream,
                    WireMessage.Heartbeat(stats.Fps, stats.DroppedFrames, stats.Mode.ToString(), State),
                    _shutdown.Token).ConfigureAwait(false);
            }
            catch
            {
                return;
            }

            try
            {
                await Task.Delay(1000, _shutdown.Token).ConfigureAwait(false);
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

        if (!_frames.TryStart(handle, new CaptureOptions { Mode = CaptureMode.BitBlt, TargetFps = 30 }, out var failure))
        {
            State = "idle";
            return WireMessage.Reply(command.RequestId, false, $"capture failed: {failure}");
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

