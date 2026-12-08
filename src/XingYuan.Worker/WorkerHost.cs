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
    private readonly PauseToken _pause = new();

    private readonly object _stateGate = new();
    private string _state = "idle";
    private nint _gameHandle;
    private CancellationTokenSource? _runCts;
    private TaskOutcome? _lastOutcome;
    private string? _currentTask;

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
                    return SetConfig(command);
                case Methods.Pause:
                    return SetPaused(true, command);
                case Methods.Resume:
                    return SetPaused(false, command);
                case Methods.CapturePreview:
                    // 预览帧是二进制大对象，塞进 4MB JSON 管道会顶掉心跳（后续走独立二进制定长通道）。
                    return WireMessage.Reply(command.RequestId, false, "capture-preview-not-implemented");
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

    /// <summary>
    /// 配置热更新：只做校验与下发，非法值必须拒绝（回明确错误名），不能“看起来成功其实没生效”。
    /// 采集模式只有 BitBlt 实现，请求 Wgc 时如实拒绝，别静默降级。
    /// </summary>
    private WireMessage SetConfig(WireMessage command)
    {
        var current = _frames.Options;
        if (!CaptureConfig.TryApply(command.Data, current, out var next, out var error))
        {
            _log.Warn($"SetConfig rejected: {error}");
            return WireMessage.Reply(command.RequestId, false, $"config-invalid:{error}");
        }

        if (next.Mode != CaptureMode.BitBlt)
        {
            return WireMessage.Reply(command.RequestId, false, $"capture-mode-unsupported:{next.Mode}");
        }

        // 区域必须和当前客户区真的有交集：否则采集每帧都是空的，任务只会看到“无帧”，
        // 现场很难判断是配置错了还是采集坏了。这里直接拒绝。
        if (next.Region is { } region)
        {
            var client = _frames.ClientRect;
            var visible = region.Intersect(new XingYuan.Core.RectI(0, 0, client.Width, client.Height));
            if (visible.IsEmpty)
            {
                _log.Warn($"SetConfig rejected: region {region} 与客户区 {client} 没有交集");
                return WireMessage.Reply(command.RequestId, false, "config-invalid:region-out-of-client");
            }
        }

        var applied = _frames.ApplyOptions(next);
        if (!applied)
        {
            return WireMessage.Reply(command.RequestId, false, "config-apply-failed:capture-not-running");
        }

        _log.Info($"config applied: fps={next.TargetFps} mode={next.Mode} region={(next.Region is null ? "full" : next.Region.ToString())}");
        return WireMessage.Reply(command.RequestId, true, null, new JsonObject
        {
            ["targetFps"] = next.TargetFps,
            ["captureMode"] = next.Mode.ToString(),
            ["region"] = next.Region is null ? null : $"{next.Region.Value.X},{next.Region.Value.Y},{next.Region.Value.Width},{next.Region.Value.Height}",
        });
    }

    private WireMessage SetPaused(bool paused, WireMessage command)
    {
        if (!_frames.IsRunning)
        {
            return WireMessage.Reply(command.RequestId, false, "capture-not-running");
        }

        if (paused)
        {
            _pause.Pause();
            _frames.SetPaused(true);
            State = "paused";
        }
        else
        {
            _pause.Resume();
            _frames.SetPaused(false);
            State = _pause.IsPaused ? "paused" : "running";
        }

        _log.Info($"{(paused ? "paused" : "resumed")} by request");
        return WireMessage.Reply(command.RequestId, true, null, new JsonObject { ["state"] = State });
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
        _currentTask = taskId;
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
                () => PositionSnapshot.Unknown,
                _pause);

            try
            {
                var graph = taskId == "capture.longrun" ? CaptureLongRunTask() : CaptureSmokeTask(taskId);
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
                State = _pause.IsPaused ? "paused" : "idle";
            }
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

    /// <summary>
    /// 长跑取样任务：8 步 × 250ms，专门用来验收“Pause 后任务停在原步骤、Resume 能接上”。
    /// 冒烟任务太快（0.1s），没法观察节点边界暂停。
    /// </summary>
    private TaskGraph CaptureLongRunTask()
    {
        var nodes = new List<TaskNode>();
        for (var i = 0; i < 8; i++)
        {
            var index = i;
            nodes.Add(new ActionNode($"sample.{index}", async (ctx, ct) =>
            {
                using var frame = ctx.TryFrame();
                if (frame is null) return ActionResult.Fail("no-frame", needsRecovery: false);
                ctx.Log.Info($"longrun {index} {frame.Lease.Meta.Width}x{frame.Lease.Meta.Height}");
                await Task.Delay(250, ct).ConfigureAwait(false);
                return ActionResult.Success;
            }));
        }

        return new TaskGraph("capture.longrun", "长跑取样", TaskCategory.Utility, new SequenceNode("root", nodes));
    }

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
            ["paused"] = _pause.IsPaused,
            ["targetFps"] = _frames.Options.TargetFps,
            ["region"] = _frames.Options.Region is null ? null : _frames.Options.Region.Value.ToString(),
            ["gameHandle"] = $"0x{_gameHandle:X}",
            ["lastTask"] = _lastOutcome?.TaskId,
            ["runningTask"] = _currentTask,
            ["lastStatus"] = _lastOutcome?.Status.ToString(),
            ["lastReason"] = _lastOutcome?.Reason,
        };
    }

    private void StopAll()
    {
        _runCts?.Cancel();
        // 停止必须同时解开暂停闸门：否则挂起在 WaitIfPausedAsync 的任务只能靠取消解围，
        // 而下次 StartTask 复用的是同一个闸门，会一直停在“暂停中”。
        _pause.Resume();
        _frames.SetPaused(false);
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
        _pause.Resume();
        _input.ReleaseAllInputs();
        _frames.SetPaused(false);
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

