using System.IO.Pipes;
using System.Text.Json.Nodes;
using XingYuan.Core;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Input;
using XingYuan.Core.Ipc;
using XingYuan.Core.Logging;
using XingYuan.Core.Replay;
using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;
using XingYuan.Worker.Selftest;

namespace XingYuan.Worker;

/// <summary>
/// Worker 宿主：只管“连接 + 分发 + 状态”。
///
/// 0-8 之前这个类同时扛着采集、录制、回放、诊断、自测任务图五份职责，
/// 六份职责共用一套私有可变状态（<c>_frames</c> / <c>_input.Backend</c> / <c>_state</c>），
/// 任何新增“换源”逻辑都要重新推演另外五处的时序。现在拆成：
/// <see cref="CaptureController"/>（采集）、<see cref="RecordingController"/>（录制）、
/// <see cref="ReplayController"/>（回放）、<see cref="DiagnosticsController"/>（诊断）、
/// <see cref="TaskLauncher"/>（任务启动与输入守门）、
/// <see cref="LongCommandDispatcher"/>（长命令异步化），
/// 任务图走 <see cref="TaskCatalog"/> + <c>Selftest/*</c>，换源统一走 <see cref="CaptureSwitcher"/>。
/// </summary>
internal sealed class WorkerHost
{
    private readonly AgentLog _log;
    private readonly JsonlRunStore _rawStore;
    private readonly IRunStore _store;
    private readonly TaskRunner _runner;
    private readonly CaptureSwitcher _switcher;
    private readonly InputArbiter _input;
    private readonly HeldKeyStore? _heldKeys;
    private readonly PauseToken _pause = new();
    private readonly WorkerState _state = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TaskCatalog _catalog = new();
    private readonly RunOwnership _ownership = new();

    private readonly CaptureController _capture;
    private readonly RecordingController _recording;
    private readonly ReplayController _replay;
    private readonly DiagnosticsController _diagnostics;
    private readonly TaskLauncher _tasks;
    private readonly LongCommandDispatcher _longCommands;

    public WorkerHost(AgentLog log, string dataDirectory, HeldKeyStore? heldKeys = null, bool includeSelfTest = true)
    {
        _log = log;
        _heldKeys = heldKeys;

        // 录制是 GB 级素材：启动时只保留最近 10 段，别让回放功能把用户盘塞满
        var pruned = RecordingHousekeeping.Prune(dataDirectory);
        if (pruned > 0) log.Info($"已清理 {pruned} 段旧录制");

        _rawStore = new JsonlRunStore(Path.Combine(dataDirectory, "runs"));
        // 0-7：运行台账外面包一层遥测，步骤一落盘就同时进时间线（运行器完全不用改）
        var collector = new DiagnosticsCollector();
        _store = new TelemetryRunStore(_rawStore, collector);
        _runner = new TaskRunner(log);
        _switcher = new CaptureSwitcher(new BitBltFrameSource());
        _input = new InputArbiter(new SendInputBackend(heldKeys));

        _capture = new CaptureController(log, _switcher, _state, _pause);
        _recording = new RecordingController(log, _switcher, _input, dataDirectory);
        _replay = new ReplayController(
            log, _switcher, _input, _store, _runner, _catalog, _state, _pause, _ownership, dataDirectory,
            () => _recording.LastPublishedSeq,
            () => _recording.RecordingDirectory,
            _shutdown.Token);
        _diagnostics = new DiagnosticsController(
            log, _switcher, collector, _input, heldKeys, _state, dataDirectory, StateJson);
        _tasks = new TaskLauncher(
            log, _switcher, _capture, _runner, _catalog, _store, _input, _state, _pause, _ownership);
        _longCommands = new LongCommandDispatcher(log, _recording, _replay, _diagnostics);

        RegisterTaskModules(includeSelfTest);
        _diagnostics.StartSampling(_shutdown.Token);
        _log.Info($"任务注册表（{_catalog.Count} 个）：{string.Join(", ", _catalog.Ids)}");
    }

    /// <summary>
    /// 任务注册表。加一个任务 = 加一行 Add()，diff 可审；不用反射扫描（AOT/裁剪友好，
    /// 而且“有哪些任务”在一处可读）。
    /// </summary>
    private void RegisterTaskModules(bool includeSelfTest)
    {
        // 回放不是自测：ReplayRun 是用户可见命令，它的任务图必须常驻。
        _catalog.Add(new ReplayModule());

        if (!includeSelfTest)
        {
            _log.Info("自测任务未注册（--selftest off）");
            return;
        }

        // 三个自测任务图默认开启（集成场景靠它们跑）。发布包可关：
        // demo.actions 会绕开前台守门真发鼠标事件，不该出现在用户手里的 exe 里。
        _catalog.Add(new CaptureSmokeModule());
        _catalog.Add(new CaptureLongRunModule());
        _catalog.Add(new DemoActionsModule());
    }

    public string State => _state.Value;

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

                // 管道是“长度前缀 + JSON”的帧格式，两个写者同时写会把长度头和载荷叉开，
                // 对端读到的就是一段乱码（实测报 '0x91' is an invalid start of a value）。
                // 心跳线程和回包线程共用这条管道，必须串行化写。
                using var writeLock = new SemaphoreSlim(1, 1);

                // 心跳用独立 CTS 收尾：对运行中的 Task 调 Dispose 会抛
                // “A task may only be disposed if it is in a completion state”（日志里真实出现过）。
                using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                var heartbeat = Task.Run(() => HeartbeatLoopAsync(stream, writeLock, heartbeatCts.Token));

                // 长命令的取消令牌跟着这条连接走：连接断了，在途的回放/导出立刻收摊。
                // 故意不 Dispose（令牌可能还在别的线程上用），只取消。
                var connectionCts = new CancellationTokenSource();

                while (!_shutdown.IsCancellationRequested && stream.IsConnected)
                {
                    var message = await PipeFraming.ReadAsync(stream, _shutdown.Token).ConfigureAwait(false);
                    if (message is null) break;
                    if (message.Kind != Kinds.Command) continue;

                    // 长命令在读循环之外派发，读循环立刻回去收下一条：
                    // 以前 ReplayRun 同步跑完整个回放，那 10 秒里 Stop / QueryState 全排在管道里进不来。
                    if (LongCommandDispatcher.IsLongCommand(message.Method))
                    {
                        _longCommands.Dispatch(stream, writeLock, message, connectionCts.Token, _shutdown.Token);
                        continue;
                    }

                    var reply = HandleCommand(message);
                    await WriteLockedAsync(stream, writeLock, reply, _shutdown.Token).ConfigureAwait(false);
                }

                connectionCts.Cancel();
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

    private async Task HeartbeatLoopAsync(NamedPipeServerStream stream, SemaphoreSlim writeLock, CancellationToken ct)
    {
        while (stream.IsConnected && !ct.IsCancellationRequested)
        {
            try
            {
                var stats = _switcher.Current.Snapshot();
                await WriteLockedAsync(stream, writeLock,
                    WireMessage.Heartbeat(stats.Fps, stats.DroppedFrames, stats.Mode.ToString(), _state.Value),
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (IOException)
            {
                return; // 对端已断，这条连接的心跳没必要继续
            }
            catch (ObjectDisposedException)
            {
                return; // 管道已释放
            }
            catch (Exception ex)
            {
                // 换源竞态下 Snapshot 可能撞上“刚被 Dispose 的旧源”。一次瞬态异常不能让心跳永久退出：
                // 心跳是 App 判定“Worker 还活着”的唯一信号，停了就等于被判失联、被杀重启。
                _log.Warn($"heartbeat 采样异常（继续）：{ex.GetType().Name}: {ex.Message}");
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

    /// <summary>
    /// 串行写一条消息。心跳和回包是两条独立的 Task，直接并发写会把帧头/载荷叉开；
    /// 持锁时间只有一次序列化 + 两次写，小消息在管道缓冲区里基本不阻塞。
    /// </summary>
    internal static async Task WriteLockedAsync(NamedPipeServerStream stream, SemaphoreSlim writeLock, WireMessage message, CancellationToken ct)
    {
        await writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await PipeFraming.WriteAsync(stream, message, ct).ConfigureAwait(false);
        }
        finally
        {
            writeLock.Release();
        }
    }

    private WireMessage HandleCommand(WireMessage command)
    {
        try
        {
            switch (command.Method)
            {
                case Methods.StartTask:
                    return _tasks.Start(command);
                case Methods.Stop:
                    StopAll();
                    return WireMessage.Reply(command.RequestId, true);
                case Methods.QueryState:
                    return WireMessage.Reply(command.RequestId, true, null, StateJson());
                case Methods.SetConfig:
                    return _capture.SetConfig(command, _tasks.GameHandle);
                case Methods.Pause:
                    return _capture.SetPaused(true, command);
                case Methods.Resume:
                    return _capture.SetPaused(false, command);
                case Methods.CapturePreview:
                    // 只回“尺寸/格式/帧龄 + ROI 通道均值”，不回原图字节：
                    // 4MB 的 JSON 管道塞不下整帧，而验收真正需要的是“颜色与几何对不对”。
                    return _capture.Preview(command);
                default:
                    // 长命令不该走到这里（已在读循环外派发）；未知方法一律明确拒绝。
                    return WireMessage.Reply(command.RequestId, false, $"unknown method {command.Method}");
            }
        }
        catch (Exception ex)
        {
            _log.Error($"command {command.Method} failed: {ex.Message}");
            return WireMessage.Reply(command.RequestId, false, ex.Message);
        }
    }

    private JsonObject StateJson()
    {
        var json = _capture.Describe();
        // 字段名与拆分前保持一致：App 与集成场景都按名字取值，顺序无所谓。
        json["state"] = _state.Value;
        json["paused"] = _pause.IsPaused;
        json["heldKeys"] = _heldKeys?.HeldKeyCount ?? 0;
        json["heldButtons"] = _heldKeys?.HeldButtonCount ?? 0;
        json["gameHandle"] = $"0x{_tasks.GameHandle:X}";
        json["lastTask"] = _tasks.LastOutcome?.TaskId;
        json["runningTask"] = _tasks.CurrentTask;
        json["lastStatus"] = _tasks.LastOutcome?.Status.ToString();
        json["lastReason"] = _tasks.LastOutcome?.Reason;
        return json;
    }

    private void StopAll()
    {
        // 先推进所有权代次：在途任务/回放的 finally 从此没有资格再写状态字。
        // 否则它们会在下面的 Stop 收尾之后把状态改回去（Stop 之后马上开的新任务会被改回 idle）。
        _ownership.Invalidate();

        // 在途长命令可能正占着采集与输入：先取消它们，再拆采集。
        // 少了这一句，Stop 只是“答应了”，实际还得等回放自己跑完（0-8 现象 B）。
        _longCommands.Cancel();

        // 录制要先收尾：否则停止采集后录制线程还在等帧，文件也不会写 meta，这段录制等于作废
        _recording.StopForShutdown();

        _tasks.CancelRun();
        _capture.StopForShutdown();
        _input.ReleaseAllInputs();
        _state.Set(WorkerState.Idle);
        _log.Info("stopped by request; input released");
    }

    /// <summary>F10 紧急停止：只做取消，不做清理以外的事情。</summary>
    public void EmergencyStop()
    {
        _log.Warn("emergency stop (F10)");
        _ownership.Invalidate();
        _longCommands.Cancel();
        _tasks.CancelRun();
        _pause.Resume();
        _input.ReleaseAllInputs();
        var frames = _switcher.Current;
        frames.SetPaused(false);
        frames.Stop();
        _state.Set(WorkerState.Idle);
    }

    public Task ShutdownAsync()
    {
        _shutdown.Cancel();
        // 关机路径与 Stop 同构：先推进代次让在途收尾失效，再按“下游写者 → 上游”的顺序收。
        // 少了采集中止，正在录制的这一段不写 meta（等于作废），WGC 也不按 Stop→Dispose 顺序释放。
        _ownership.Invalidate();
        _longCommands.Cancel();
        _tasks.CancelRun();
        _recording.StopForShutdown();
        _capture.StopForShutdown();
        _switcher.Current.Dispose();
        _input.ReleaseAllInputs();
        _rawStore.Dispose();
        return Task.CompletedTask;
    }
}
