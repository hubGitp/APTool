using System.IO.Pipes;
using System.Text.Json.Nodes;
using System.Threading;
using XingYuan.Core;
using XingYuan.Core.Capture;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Input;
using XingYuan.Core.Ipc;
using XingYuan.Core.Logging;
using XingYuan.Core.Replay;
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
    private readonly JsonlRunStore _rawStore;
    private readonly IRunStore _store;
    private readonly DiagnosticsCollector _diagnostics = new();
    private readonly string _dataDirectory;
    private readonly TaskRunner _runner;
    /// <summary>
    /// 采集源会被换掉（SetConfig 换模式 / 回放 / 停止 / 关机），全部发生在管道线程；
    /// 采样线程在另一条线程上读它，所以必须 volatile —— 否则它可能一直盯着已经释放的旧实现，
    /// 表现就是"换了模式之后帧时间线静默断掉"。
    /// </summary>
    private volatile IFrameSource _frames;
    private readonly InputArbiter _input;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly PauseToken _pause = new();
    private Thread? _telemetryThread;
    private RectI _lastLoggedRect;

    private readonly object _stateGate = new();
    private readonly HeldKeyStore? _heldKeys;
    private string _state = "idle";
    private nint _gameHandle;
    private CancellationTokenSource? _runCts;
    private TaskOutcome? _lastOutcome;
    private string? _currentTask;
    private string _captureFallback = string.Empty;
    private bool _usingWarp;

    public WorkerHost(AgentLog log, string dataDirectory, HeldKeyStore? heldKeys = null)
    {
        _log = log;
        _dataDirectory = dataDirectory;
        // 录制是 GB 级素材：启动时只保留最近 10 段，别让回放功能把用户盘塞满
        var pruned = RecordingHousekeeping.Prune(dataDirectory);
        if (pruned > 0) log.Info($"已清理 {pruned} 段旧录制");
        _rawStore = new JsonlRunStore(Path.Combine(dataDirectory, "runs"));
        // 0-7：运行台账外面包一层遥测，步骤一落盘就同时进时间线（运行器完全不用改）
        _store = new TelemetryRunStore(_rawStore, _diagnostics);
        _runner = new TaskRunner(log);
        _frames = new BitBltFrameSource();
        _heldKeys = heldKeys;
        _input = new InputArbiter(new SendInputBackend(heldKeys));
        // 输入守门：每次发键/点击前确认目标窗口仍在前台且客户区几何没变。
        // 不做这一步，游戏失焦时点击会落到桌面/别的窗口上（本机实测能点开开始菜单）。
        _input.Preflight = () =>
        {
            if (_gameHandle == 0 || !Win32.IsWindow(_gameHandle))
            {
                _input.ReleaseAllInputs();
                return (false, "window-gone");
            }

            if (!GameWindowFinder.IsForeground(_gameHandle))
            {
                // 失焦不只是“别再发新键”：已经按下去的那几个键必须立刻抬起来，
                // 否则游戏在后台一直收到 W 键按住，人物会自己一直走。
                _input.ReleaseAllInputs();
                return (false, "not-foreground");
            }

            if (!GameWindowFinder.TryGetClientRect(_gameHandle, out var rect) || rect != _frames.ClientRect)
            {
                _input.ReleaseAllInputs();
                // 几何变化是"点击莫名偏了"的头号原因，但这条以前一句日志都不留，
                // 出事时只能靠猜。只在"变化"那一刻记一条（同一个矩形不会重复刷屏）。
                if (rect != _lastLoggedRect)
                {
                    _log.Warn($"geometry changed: {_lastLoggedRect} → {rect}（按下全部抬起，输入被拦）");
                    _lastLoggedRect = rect;
                }

                return (false, "geometry-changed");
            }

            return (true, "ok");
        };

        // 0-7 采样线程：10ms 轮询、序号去重。只为“最近 10 秒发生了什么”留证据，
        // 不订阅回调（采集源没有回调接口），也不拷像素（拷一帧 6MB、30fps 就是 180MB/s）。
        _telemetryThread = new Thread(SampleTelemetryLoop) { IsBackground = true, Name = "telemetry" };
        _telemetryThread.Start();
    }

    private void SampleTelemetryLoop()
    {
        long lastSequence = -1;
        long lastTotal = -1;
        var failures = 0;
        var warned = false;
        while (!_shutdown.IsCancellationRequested)
        {
            try
            {
                // 每轮只读一次字段：换源发生在管道线程，两次读可能拿到两个不同实现。
                // 这个字段已声明 volatile，配合 DNS 顺序，采样线程能看到最新的采集源。
                var frames = _frames;
                if (frames.IsRunning)
                {
                    // 用"总帧数有没有变"做门闩，避免 100Hz 空转去租一帧：
                    // FramePool.TryGetLatest 每次都会 new FrameLease 并 Pin/Unpin，
                    // 30fps 下常驻 100 次/秒的分配与引用计数纯属浪费。
                    var stats = frames.Snapshot();
                    if (stats.TotalFrames != lastTotal && frames.TryGetLatest(out var lease))
                    {
                        using (lease)
                        {
                            var meta = lease.Meta;
                            lastTotal = stats.TotalFrames;
                            if (meta.Sequence != lastSequence)
                            {
                                lastSequence = meta.Sequence;
                                _diagnostics.AddFrame(new FrameSample(
                                    meta.Sequence,
                                    Clock.NowTicks(),
                                    DateTimeOffset.Now,
                                    Clock.AgeMs(meta.TimestampTicks),
                                    meta.ClientRect,
                                    meta.Format,
                                    stats.CopyMs,
                                    stats.ReadbackMs,
                                    stats.PackMs,
                                    stats.TotalFrames,
                                    stats.DroppedFrames));
                            }
                        }
                    }
                }
                else
                {
                    // 没在采集就没必要 100Hz 空转
                    Thread.Sleep(50);
                }
            }
            catch (Exception ex)
            {
                // 采集源正被换掉（Dispose 后取帧会抛）时不应该退出，但**也不能静默**：
                // 排障时"帧时间线为什么突然断了"必须能在日志里找到答案。
                failures++;
                if (!warned)
                {
                    warned = true;
                    _log.Warn($"telemetry 采样异常，时间线可能中断：{ex.GetType().Name}: {ex.Message}");
                }
                else if (failures % 100 == 0)
                {
                    _log.Warn($"telemetry 采样连续异常 {failures} 次（最近：{ex.GetType().Name}）");
                }
            }

            Thread.Sleep(10);
        }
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

                // 管道是“长度前缀 + JSON”的帧格式，两个写者同时写会把长度头和载荷叉开，
                // 对端读到的就是一段乱码（实测报 '0x91' is an invalid start of a value）。
                // 心跳线程和回包线程共用这条管道，必须串行化写。
                using var writeLock = new SemaphoreSlim(1, 1);

                // 心跳用独立 CTS 收尾：对运行中的 Task 调 Dispose 会抛
                // “A task may only be disposed if it is in a completion state”（日志里真实出现过）。
                using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                var heartbeat = Task.Run(() => HeartbeatLoopAsync(stream, writeLock, heartbeatCts.Token));

                while (!_shutdown.IsCancellationRequested && stream.IsConnected)
                {
                    var message = await PipeFraming.ReadAsync(stream, _shutdown.Token).ConfigureAwait(false);
                    if (message is null) break;
                    if (message.Kind != Kinds.Command) continue;

                    var reply = HandleCommand(message);
                    await WriteLockedAsync(stream, writeLock, reply, _shutdown.Token).ConfigureAwait(false);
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

    private async Task HeartbeatLoopAsync(NamedPipeServerStream stream, SemaphoreSlim writeLock, CancellationToken ct)
    {
        while (stream.IsConnected && !ct.IsCancellationRequested)
        {
            try
            {
                var stats = _frames.Snapshot();
                await WriteLockedAsync(stream, writeLock,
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

    /// <summary>
    /// 串行写一条消息。心跳和回包是两条独立的 Task，直接并发写会把帧头/载荷叉开；
    /// 持锁时间只有一次序列化 + 两次写，小消息在管道缓冲区里基本不阻塞。
    /// </summary>
    private static async Task WriteLockedAsync(NamedPipeServerStream stream, SemaphoreSlim writeLock, WireMessage message, CancellationToken ct)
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
                    // 只回“尺寸/格式/帧龄 + ROI 通道均值”，不回原图字节：
                    // 4MB 的 JSON 管道塞不下整帧，而验收真正需要的是“颜色与几何对不对”。
                    return CapturePreview(command);
                case Methods.RecordStart:
                    return RecordStart(command);
                case Methods.RecordStop:
                    return RecordStop(command);
                case Methods.ReplayRun:
                    return ReplayRun(command);
                case Methods.InputProbe:
                    return InputProbe(command);
                case Methods.ExportDiagnostics:
                    return ExportDiagnostics(command);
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
    /// 配置热更新：校验 → （模式变了就重启采集）→ 否则原地热更。
    /// 非法值必须拒绝（回明确错误名），不能“看起来成功其实没生效”。
    /// 显式要求 WGC 而平台不支持时，采集层会降级 BitBlt，并把原因回在回包里（不静默）。
    /// </summary>
    private WireMessage SetConfig(WireMessage command)
    {
        // 回放进行中拒绝改配置：SetConfig 会重建采集源，把回放帧源换掉，正在跑的回放任务立刻断帧。
        if (State == "replaying")
        {
            return WireMessage.Reply(command.RequestId, false, "replay-active");
        }

        var current = _frames.Options;
        if (!CaptureConfig.TryApply(command.Data, current, out var next, out var error))
        {
            _log.Warn($"SetConfig rejected: {error}");
            return WireMessage.Reply(command.RequestId, false, $"config-invalid:{error}");
        }

        if (!_frames.IsRunning)
        {
            return WireMessage.Reply(command.RequestId, false, "config-apply-failed:capture-not-running");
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

        // Auto 是“让采集层自己挑”，它和任何已运行的具体实现都等价；否则每次带 Auto 的
        // SetConfig 都会白拆一次采集（掉帧 + 重建 GPU 池）。
        if (next.Mode != CaptureMode.Auto && next.Mode != _frames.Mode)
        {
            // 采集模式是“实现级”的：换模式必须重建采集源，不是改个字段就行。
            if (!StartCapture(_gameHandle, next, out var restartReason))
            {
                return WireMessage.Reply(command.RequestId, false, $"config-apply-failed:{restartReason}");
            }
        }
        else if (!_frames.ApplyOptions(next with { Mode = _frames.Mode }))
        {
            if (!StartCapture(_gameHandle, next, out var restartReason))
            {
                return WireMessage.Reply(command.RequestId, false, $"config-apply-failed:{restartReason}");
            }
        }

        var applied = _frames.Options;
        _log.Info($"config applied: fps={applied.TargetFps} mode={_frames.Mode} format={applied.OutputFormat} pool={applied.FramePoolSize} region={(applied.Region is null ? "full" : applied.Region.ToString())}");
        return WireMessage.Reply(command.RequestId, true, null, new JsonObject
        {
            ["targetFps"] = applied.TargetFps,
            ["captureMode"] = _frames.Mode.ToString(),
            ["captureFallback"] = _captureFallback,
            ["outputFormat"] = applied.OutputFormat.ToString(),
            ["framePoolSize"] = applied.FramePoolSize,
            ["region"] = applied.Region is null ? null : $"{applied.Region.Value.X},{applied.Region.Value.Y},{applied.Region.Value.Width},{applied.Region.Value.Height}",
        });
    }

    /// <summary>当前帧的“体检回执”：几何、格式、帧龄与 ROI 通道均值。像素级验收靠它，不靠截图。</summary>
    private WireMessage CapturePreview(WireMessage command)
    {
        if (!_frames.TryGetLatest(out var lease))
        {
            return WireMessage.Reply(command.RequestId, false, "no-frame");
        }

        using (lease)
        {
            var meta = lease.Meta;
            var (b, g, r) = PixelPacker.AverageBgr(lease.Span, meta.Width, meta.Height, meta.Stride, meta.BytesPerPixel);
            return WireMessage.Reply(command.RequestId, true, null, new JsonObject
            {
                ["width"] = meta.Width,
                ["height"] = meta.Height,
                ["format"] = meta.Format.ToString(),
                ["seq"] = meta.Sequence,
                ["ageMs"] = Math.Round(Clock.AgeMs(meta.TimestampTicks), 1),
                ["b"] = Math.Round(b, 1),
                ["g"] = Math.Round(g, 1),
                ["r"] = Math.Round(r, 1),
                ["clientRect"] = meta.ClientRect.ToString(),
                ["captureMode"] = _frames.Mode.ToString(),
            });
        }
    }

    // ── 0-6 回放骨架：录帧 + 录动作 → 回放帧 + 假输入重演 → 比动作序列 ──

    private RecordingWriter? _recorder;
    private Thread? _recordThread;
    private volatile bool _recording;
    private volatile int _lastPublishedSeq;
    private string _recordingDirectory = string.Empty;

    /// <summary>开始录制：帧按“有新帧才写”落盘，输入后端换成“转发 + 记录”装饰器。</summary>
    private WireMessage RecordStart(WireMessage command)
    {
        if (_recorder is not null)
        {
            return WireMessage.Reply(command.RequestId, false, "record-already-running");
        }

        if (!_frames.IsRunning)
        {
            return WireMessage.Reply(command.RequestId, false, "capture-not-running");
        }

        if (!_frames.TryGetLatest(out var lease))
        {
            return WireMessage.Reply(command.RequestId, false, "no-frame");
        }

        string name;
        FrameMeta meta;
        using (lease)
        {
            meta = lease.Meta;
        }

        // 带 ROI 的记录里，帧尺寸是 ROI 尺寸、ClientRect 已是 ROI 的屏幕矩形；
        // 回放会原样带回这个矩形，下游若按“客户区全尺寸”算 ROI 就会错一个偏移。
        // 与其录一段“看着能跑、其实坐标全偏”的素材，不如当场拒绝。
        if (_frames.Options.Region is not null)
        {
            return WireMessage.Reply(command.RequestId, false, "record-region-unsupported:请先 SetConfig region=null 再录");
        }

        name = RecordingWriter.SanitizeName(command.Data?["name"]?.ToString() ?? string.Empty);

        RecordingWriter writer;
        try
        {
            writer = RecordingWriter.Create(_dataDirectory, name, meta);
        }
        catch (Exception ex)
        {
            return WireMessage.Reply(command.RequestId, false, $"record-create-failed:{ex.Message}");
        }

        // 输入记录器包在真实后端外面：先转发再记录，录制不改真实时序。
        var recordingBackend = new RecordingInputBackend(_input.Backend, writer, () => _lastPublishedSeq);
        if (!_input.TryReplaceBackend(recordingBackend, out var realBackend))
        {
            writer.Dispose();
            return WireMessage.Reply(command.RequestId, false, "record-input-busy");
        }

        _recorder = writer;
        _recordingDirectory = writer.Directory;
        _recording = true;
        _recordThread = new Thread(() => RecordLoop(writer)) { IsBackground = true, Name = "record-frames" };
        _recordThread.Start();
        _log.Info($"recording started: {writer.Directory} 输入后端={recordingBackend.Name}");

        return WireMessage.Reply(command.RequestId, true, null, new JsonObject
        {
            ["directory"] = writer.Directory,
            ["width"] = meta.Width,
            ["height"] = meta.Height,
            ["format"] = meta.Format.ToString(),
            ["inputBackend"] = recordingBackend.Name,
        });
    }

    /// <summary>录制线程：只写“新帧”，同一帧重复读到不重复落盘（否则回放的时间轴会被拉长）。</summary>
    private void RecordLoop(RecordingWriter writer)
    {
        var lastTicks = 0L;
        while (_recording)
        {
            try
            {
                if (_frames.TryGetLatest(out var lease))
                {
                    using (lease)
                    {
                        if (lease.Meta.TimestampTicks != lastTicks)
                        {
                            lastTicks = lease.Meta.TimestampTicks;
                            if (writer.TryAppendFrame(lease.Meta, lease.Span))
                            {
                                // 动作里记的帧序号必须是“录制内的第几帧”，不能是采集的全局序号：
                                // 回放的进度是自己从 0 数起的，两个域一比就永远等不到（会白等到超时）。
                                _lastPublishedSeq = writer.FrameCount;
                            }
                            else
                            {
                                // 几何/格式变了：继续录只会录进废数据，直接停下并留痕。
                                _log.Warn("录制的帧格式与录制头不一致，停止录制");
                                break;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"record loop: {ex.Message}");
            }

            Thread.Sleep(10);
        }
    }

    private WireMessage RecordStop(WireMessage command)
    {
        if (_recorder is null)
        {
            return WireMessage.Reply(command.RequestId, false, "record-not-running");
        }

        _recording = false;
        _recordThread?.Join(TimeSpan.FromSeconds(2));
        _recordThread = null;

        RecordingMeta meta;
        var writer = _recorder;
        _recorder = null;
        try
        {
            meta = writer.Close();
        }
        catch (Exception ex)
        {
            return WireMessage.Reply(command.RequestId, false, $"record-close-failed:{ex.Message}");
        }

        // 把输入后端换回真实后端（录制装饰器只保留记录职责，不能继续持有）
        if (_input.Backend is RecordingInputBackend decorated && _input.TryReplaceBackend(ReplaceInner(decorated), out _))
        {
            // 恢复成功：装饰器随录制一起结束
        }

        _log.Info($"recording stopped: frames={meta.FrameCount} actions={meta.ActionCount} dir={writer.Directory}");
        return WireMessage.Reply(command.RequestId, true, null, new JsonObject
        {
            ["directory"] = writer.Directory,
            ["frames"] = meta.FrameCount,
            ["actions"] = meta.ActionCount,
        });
    }

    /// <summary>录制装饰器里包着的真实后端（没有就返回原对象，绝不返回 null 让输入失去后端）。</summary>
    private static IInputBackend ReplaceInner(RecordingInputBackend decorated) => decorated.Inner;

    /// <summary>
    /// 回放一次：换回放帧源 + 假输入，跑“按录制动作重演”的任务图，最后回动作序列哈希。
    /// 判定一致性的是 <see cref="ActionSequence.Hash"/>，所以 5 次调用把 5 个哈希一比就有结论。
    /// </summary>
    private WireMessage ReplayRun(WireMessage command)
    {
        var recordingPath = command.Data?["recording"]?.ToString();
        if (string.IsNullOrWhiteSpace(recordingPath))
        {
            recordingPath = _recordingDirectory;
        }

        if (string.IsNullOrWhiteSpace(recordingPath) || !Directory.Exists(recordingPath))
        {
            // 允许只给录制名（客户端只想知道“刚才那段”时不用记绝对路径）
            var byName = Path.Combine(_dataDirectory, "recordings", recordingPath ?? string.Empty);
            if (Directory.Exists(byName)) recordingPath = byName;
        }

        if (string.IsNullOrWhiteSpace(recordingPath) || !Directory.Exists(recordingPath))
        {
            return WireMessage.Reply(command.RequestId, false, $"recording-not-found:{recordingPath}");
        }

        lock (_stateGate)
        {
            if (_state != "idle")
            {
                return WireMessage.Reply(command.RequestId, false, $"busy: {_state}");
            }

            _state = "replaying";
        }

        var timeoutMs = command.Data?["timeoutMs"]?.GetValue<int>() ?? 10000;
        var fake = new FakeInputBackend(() => _lastPublishedSeq);
        var savedPreflight = _input.Preflight;
        var savedBackend = _input.Backend;
        Recording? recording = null;
        ReplayFrameSource? source = null;
        var hash = string.Empty;
        var actions = 0;
        string? failure = null;

        try
        {
            TeardownFrameSource();
            recording = Recording.Open(recordingPath);
            source = new ReplayFrameSource(recording);
            if (!source.TryStart(0, source.Options, out var failureReason))
            {
                State = "idle";
                return WireMessage.Reply(command.RequestId, false, $"replay-start-failed:{failureReason}");
            }

            _frames = source;
            // 回放不该被“窗口不在前台”拦住：它根本不碰真窗口
            _input.Preflight = null;
            if (!_input.TryReplaceBackend(fake, out _))
            {
                State = "idle";
                return WireMessage.Reply(command.RequestId, false, "replay-input-busy");
            }

            var runId = $"{DateTime.Now:yyyyMMdd-HHmmss}-replay";
            var ctx = new TaskContext(runId, _frames, _input, _store, _log, () => PositionSnapshot.Unknown, _pause);
            var graph = ReplayTask(source);
            using var cts = new CancellationTokenSource(timeoutMs);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, _shutdown.Token);
            var outcome = _runner.RunAsync(graph, ctx, linked.Token).GetAwaiter().GetResult();
            hash = ActionSequence.Hash(fake.Actions);
            actions = fake.Actions.Count;
            if (outcome.Status != TaskRunStatus.Succeeded)
            {
                failure = $"{outcome.Status}:{outcome.Reason}";
            }

            _log.Info($"replay finished: {outcome.Status} frames={source.FrameCount} actions={actions} hash={hash}");
        }
        catch (Exception ex)
        {
            failure = $"{ex.GetType().Name}:{ex.Message}";
            _log.Error($"replay failed: {ex}");
        }
        finally
        {
            _input.Preflight = savedPreflight;
            _input.TryReplaceBackend(savedBackend, out _);
            TeardownFrameSource();
            recording?.Dispose();
            State = _pause.IsPaused ? "paused" : "idle";
        }

        if (failure is not null)
        {
            return WireMessage.Reply(command.RequestId, false, $"replay-failed:{failure}");
        }

        return WireMessage.Reply(command.RequestId, true, null, new JsonObject
        {
            ["hash"] = hash,
            ["actions"] = actions,
            ["expected"] = ActionSequence.Hash(source?.Actions ?? Array.Empty<RecordedAction>()),
            ["expectedActions"] = source?.Actions.Count ?? 0,
            ["recording"] = recordingPath,
        });
    }

    /// <summary>回放任务图：每个动作等“回放进度追上它记录的帧序号”再执行，顺序与帧序都被还原。</summary>
    private static TaskGraph ReplayTask(ReplayFrameSource source)
    {
        var actions = source.Actions;
        var nodes = new List<TaskNode>();
        for (var i = 0; i < actions.Count; i++)
        {
            var action = actions[i];
            var index = i;
            nodes.Add(new ActionNode($"replay.{index:000}", async (ctx, ct) =>
            {
                // 回放帧源按录制时间轴发帧：等它追到这条动作记录时的帧，再发动作
                var deadline = Clock.NowTicks() + Clock.MsToTicks(2000);
                while (source.PublishedIndex <= action.FrameSeq && Clock.NowTicks() < deadline)
                {
                    await Task.Delay(20, ct).ConfigureAwait(false);
                }

                if (ctx.InputLease is null) return ActionResult.Fail("no-input-lease");

                var backend = ctx.InputLease.Backend;
                switch (action.Kind)
                {
                    case ReplayActionKind.Move:
                        backend.MouseMove(action.A, action.B);
                        break;
                    case ReplayActionKind.ButtonDown:
                        backend.MouseDown((XingYuan.Core.Input.InputButton)action.A);
                        break;
                    case ReplayActionKind.ButtonUp:
                        backend.MouseUp((XingYuan.Core.Input.InputButton)action.A);
                        break;
                    case ReplayActionKind.KeyDown:
                        backend.KeyDown(action.A);
                        break;
                    case ReplayActionKind.KeyUp:
                        backend.KeyUp(action.A);
                        break;
                    case ReplayActionKind.Scroll:
                        backend.Scroll(action.A);
                        break;
                    default:
                        return ActionResult.Fail($"unknown-action:{action.Kind}");
                }

                return ActionResult.Success;
            }));
        }

        return new TaskGraph(
            Id: "replay",
            Name: "回放：重演录制动作",
            Category: TaskCategory.Utility,
            Root: new SequenceNode("replay.root", nodes));
    }

    /// <summary>
    /// 零漂移探测：发一次绝对移动（可选再点一下），再读回系统里真实的光标位置。
    /// 之所以在 Worker 里做而不是测试端做：只有 Worker 的 DPI/虚拟桌面上下文与真正发键时一致，
    /// 测试端读到的坐标可能被 DPI 虚拟化，测出来的偏差不能作数。
    /// </summary>
    private WireMessage InputProbe(WireMessage command)
    {
        if (State != "idle")
        {
            return WireMessage.Reply(command.RequestId, false, $"busy: {State}");
        }

        var x = command.Data?["x"]?.GetValue<int>() ?? 0;
        var y = command.Data?["y"]?.GetValue<int>() ?? 0;
        var click = command.Data?["click"]?.GetValue<bool>() ?? false;

        try
        {
            var backend = _input.Backend;
            backend.MouseMove(x, y);

            // SendInput 是异步的：发完立刻 GetCursorPos 常常还是旧位置，必须短轮询直到稳定。
            // 判“稳定”用 ±1px 而不是严格相等：绝对坐标是 0..65535 归一化的，
            // 1920 宽下每个整数像素约等于 34 个单位，回读必然有 1px 取整误差。
            var point = default(Win32.POINT);
            var deadline = Clock.NowTicks() + Clock.MsToTicks(30);
            var settled = false;
            while (Clock.NowTicks() < deadline)
            {
                if (Win32.GetCursorPos(out point))
                {
                    var offX = Math.Abs(point.X - x);
                    var offY = Math.Abs(point.Y - y);
                    if (offX <= 1 && offY <= 1)
                    {
                        settled = true;
                        break;
                    }
                }

                Thread.Sleep(2);
            }

            if (!settled) Win32.GetCursorPos(out point);

            if (click)
            {
                backend.MouseDown(InputButton.Left);
                Thread.Sleep(20);
                backend.MouseUp(InputButton.Left);
            }

            return WireMessage.Reply(command.RequestId, true, null, new JsonObject
            {
                ["x"] = x,
                ["y"] = y,
                ["cursorX"] = point.X,
                ["cursorY"] = point.Y,
                ["dx"] = point.X - x,
                ["dy"] = point.Y - y,
                ["settled"] = settled,
                ["heldKeys"] = _heldKeys?.HeldKeyCount ?? 0,
                ["heldButtons"] = _heldKeys?.HeldButtonCount ?? 0,
            });
        }
        catch (Exception ex)
        {
            return WireMessage.Reply(command.RequestId, false, $"input-probe-failed:{ex.Message}");
        }
    }

    /// <summary>
    /// 一键导出诊断包。设计取舍：缩略图在"导出这一瞬间"抓（而不是持续缓存），
    /// 这样常态开销为零，代价是包里的图对应导出时刻而不是出错时刻——
    /// 但帧时间线记录了出错前后 10 秒的全部帧号，配合日志足够回溯。
    /// </summary>
    private WireMessage ExportDiagnostics(WireMessage command)
    {
        var note = command.Data?["note"]?.ToString() ?? string.Empty;
        var includeFrame = command.Data?["includeFrame"]?.GetValue<bool>() ?? true;

        byte[]? image = null;
        var frameSequence = -1L;
        if (includeFrame)
        {
            try
            {
                if (_frames.TryGetLatest(out var lease))
                {
                    using (lease)
                    {
                        var meta = lease.Meta;
                        image = BmpWriter.Encode(lease.Span, meta.Width, meta.Height, meta.Stride, meta.Format, 960);
                        frameSequence = meta.Sequence;
                    }
                }
            }
            catch (Exception ex)
            {
                // 图抓不到不影响定位能力：frames.csv 与日志才是主证据
                _log.Warn($"diagnostics: 缩略图抓取失败（{ex.GetType().Name}: {ex.Message}）");
                image = null;
            }
        }

        // 诊断目录放在数据目录的同级：`...\XingYuan\diagnostics`，卸载时和 worker 一起清
        var diagnosticsDirectory = Path.Combine(
            Path.GetDirectoryName(_dataDirectory) ?? _dataDirectory,
            "diagnostics");

        try
        {
            var result = DiagnosticsBundle.Create(new DiagnosticsRequest
            {
                OutputDirectory = diagnosticsDirectory,
                WorkerVersion = "0.0.1-phase0",
                Collector = _diagnostics,
                State = StateJson(),
                Log = _log,
                RecordingsDirectory = Path.Combine(_dataDirectory, "recordings"),
                Note = note,
                FrameImage = image,
                FrameSequence = frameSequence,
                // ROI 模式下这一帧只是客户区的一块，文件名标出来，免得被当成全屏画面
                FrameLabel = _frames.Options.Region is null ? "full" : "roi",
            });

            _log.Info($"diagnostics exported: {result.Path} bytes={result.Bytes} entries={result.Entries}");
            return WireMessage.Reply(command.RequestId, true, null, new JsonObject
            {
                ["path"] = result.Path,
                ["bytes"] = result.Bytes,
                ["entries"] = result.Entries,
                ["frames"] = _diagnostics.Frames.Count,
                ["steps"] = _diagnostics.Steps.Count,
                ["includesFrame"] = image is not null,
            });
        }
        catch (Exception ex)
        {
            // 磁盘满/被杀软锁文件都走这里：必须回明确错误，不能把管道连接带崩
            _log.Error($"diagnostics export failed: {ex.Message}");
            return WireMessage.Reply(command.RequestId, false, $"diagnostics-write-failed:{ex.Message}");
        }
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

    /// <summary>
    /// 按“当前配置 + 命令里的补丁”算出采集配置。复用 CaptureConfig 校验，
    /// 这样 StartTask 和 SetConfig 对非法值的行为完全一致。
    /// </summary>
    private bool TryBuildOptions(WireMessage command, out CaptureOptions options, out string error)
    {
        var patch = new JsonObject();
        foreach (var key in new[] { "targetFps", "captureMode", "outputFormat", "framePoolSize" })
        {
            if (command.Data?[key] is { } node) patch[key] = node.DeepClone();
        }

        return CaptureConfig.TryApply(patch, _frames.Options, out options, out error);
    }

    /// <summary>
    /// 建采集源：WGC 优先，失败自动降级 BitBlt（原因存 `captureFallback` 并回给调用方）。
    /// 任何一步失败都不会留下半个采集线程——先 Dispose 再换实现。
    /// </summary>
    private bool StartCapture(nint handle, CaptureOptions desired, out string reason)
    {
        TeardownFrameSource();
        reason = "ok";
        _captureFallback = string.Empty;
        _usingWarp = false;

        if (desired.Mode is CaptureMode.Wgc or CaptureMode.Auto)
        {
            var wgc = new WgcFrameSource();
            try
            {
                if (wgc.TryStart(handle, desired with { Mode = CaptureMode.Wgc }, out var wgcFailure))
                {
                    _frames = wgc;
                    _usingWarp = wgc.UsingWarp;
                    _log.Info($"capture started: WGC fps={desired.TargetFps}{(wgc.UsingWarp ? " (WARP 软件设备)" : string.Empty)}");
                    return true;
                }

                _captureFallback = $"wgc-failed:{wgcFailure}:{wgc.LastError}";
            }
            catch (Exception ex)
            {
                // WinRT 投影（FromAbi/激活）可能抛异常：这属于“WGC 不可用”，不是 Worker 致命错误，
                // 捕获在这里才不会把整条管道服务带走。
                _captureFallback = $"wgc-threw:{ex.GetType().Name}:{ex.Message}";
            }

            _log.Warn($"WGC 不可用（{_captureFallback}），回退 BitBlt");
            wgc.Dispose();
            if (desired.Mode == CaptureMode.Wgc)
            {
                reason = _captureFallback; // 显式要求 WGC 却降级了：调用方必须知道原因
            }
        }

        var bitblt = new BitBltFrameSource();
        try
        {
            if (bitblt.TryStart(handle, desired with { Mode = CaptureMode.BitBlt }, out var fallbackFailure))
            {
                _frames = bitblt;
                _log.Info($"capture started: BitBlt fps={desired.TargetFps}");
                return true;
            }

            reason = $"capture-failed:{fallbackFailure}";
        }
        catch (Exception ex)
        {
            reason = $"capture-threw:{ex.GetType().Name}:{ex.Message}";
        }

        bitblt.Dispose();
        _frames = new BitBltFrameSource(); // 留一个可查询的空实现，免得后续 QueryState 碰到已释放对象
        return false;
    }

    private void TeardownFrameSource()
    {
        try
        {
            _frames.Stop();
        }
        finally
        {
            _frames.Dispose();
            _frames = new BitBltFrameSource();
        }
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

        var handle = ResolveWindow(command);
        if (handle == 0)
        {
            State = "idle";
            _log.Warn("start failed: window-not-found");
            return WireMessage.Reply(command.RequestId, false, "window-not-found");
        }

        _gameHandle = handle;
        _log.Info($"game window 0x{handle:X} title='{GameWindowFinder.Title(handle)}'");

        if (!TryBuildOptions(command, out var options, out var configError))
        {
            State = "idle";
            _log.Warn($"start failed: config-invalid:{configError}");
            return WireMessage.Reply(command.RequestId, false, $"config-invalid:{configError}");
        }

        if (!StartCapture(handle, options, out var startReason))
        {
            State = "idle";
            _log.Warn($"capture start failed: {startReason}");
            return WireMessage.Reply(command.RequestId, false, $"capture failed: {startReason}");
        }

        // 宽高比自检：所有 ROI 都按 16:9 参考系写死，非 16:9 时“识别框对、点击偏”。
        // Phase 0 先明确告警并把结论放进状态（不拦任务，因为采集冒烟不需要 ROI）；
        // 带 ROI 的业务任务上线时必须改成硬拒绝。
        var started = _frames.ClientRect;
        _lastLoggedRect = started;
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
                var graph = taskId switch
                {
                    "capture.longrun" => CaptureLongRunTask(),
                    "demo.actions" => DemoActionsTask(),
                    _ => CaptureSmokeTask(taskId),
                };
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

    /// <summary>
    /// 回放自测用的固定动作任务：5 次点击落在固定的帧内像素上。
    /// 它只用于“录制 → 回放”的端到端自测（点的是测试窗口，不碰游戏），
    /// 也是 0-6 唯一能让动作序列可复现的最小脚本。
    /// </summary>
    private static TaskGraph DemoActionsTask()
    {
        var points = new[] { (320, 180), (100, 60), (540, 300), (320, 180), (60, 300) };
        var nodes = new List<TaskNode>();
        for (var i = 0; i < points.Length; i++)
        {
            var (px, py) = points[i];
            var index = i;
            nodes.Add(new ActionNode($"demo.click.{index}", async (ctx, ct) =>
            {
                await Task.Delay(150, ct).ConfigureAwait(false);
                if (ctx.InputLease is null) return ActionResult.Fail("no-input-lease");

                // 自测脚本故意绕过“前台守门”：测试窗口是置顶的，鼠标点的是指针下的窗口而不是焦点窗口，
                // 所以点击只会落在测试窗口上。这样自测不依赖“谁能抢到前台”，也就不会被环境卡住。
                using var frame = ctx.TryFrame();
                if (frame is null) return ActionResult.Fail("no-frame");
                var screen = Coordinates.FrameToScreen(frame.Lease.Meta.ClientRect, px, py);
                var backend = ctx.InputLease.Backend;
                backend.MouseMove((int)Math.Round(screen.X), (int)Math.Round(screen.Y));
                Thread.Sleep(15);
                backend.MouseDown(InputButton.Left);
                Thread.Sleep(25);
                backend.MouseUp(InputButton.Left);
                return ActionResult.Success;
            }));
        }

        return new TaskGraph(
            Id: "demo.actions",
            Name: "回放自测：固定点击序列",
            Category: TaskCategory.Utility,
            Root: new SequenceNode("demo.root", nodes));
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
            ["totalFrames"] = stats.TotalFrames,
            ["captureMode"] = stats.Mode.ToString(),
            ["captureFallback"] = _captureFallback,
            ["captureError"] = _frames is WgcFrameSource wgc ? wgc.LastError : string.Empty,
            ["device"] = _usingWarp ? "warp" : "hardware",
            ["copyMs"] = Math.Round(stats.CopyMs, 2),
            ["readbackMs"] = Math.Round(stats.ReadbackMs, 2),
            ["packMs"] = Math.Round(stats.PackMs, 2),
            ["aspectOk"] = XingYuan.Core.Vision.Coordinates.IsStandardAspect(_frames.ClientRect.Width, _frames.ClientRect.Height),
            ["frameSize"] = $"{_frames.ClientRect.Width}x{_frames.ClientRect.Height}",
            ["paused"] = _pause.IsPaused,
            ["heldKeys"] = _heldKeys?.HeldKeyCount ?? 0,
            ["heldButtons"] = _heldKeys?.HeldButtonCount ?? 0,
            ["targetFps"] = _frames.Options.TargetFps,
            ["outputFormat"] = _frames.Options.OutputFormat.ToString(),
            ["framePoolSize"] = _frames.Options.FramePoolSize,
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
        // 录制要先收尾：否则停止采集后录制线程还在等帧，文件也不会写 meta，这段录制等于作废
        if (_recorder is not null)
        {
            _recording = false;
            _recordThread?.Join(TimeSpan.FromSeconds(2));
            _recordThread = null;
            try { _recorder.Close(); } catch { /* 停止路径不能因为录制报错而中断 */ }
            _recorder = null;
            if (_input.Backend is RecordingInputBackend decorated) _input.TryReplaceBackend(decorated.Inner, out _);
        }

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
        _rawStore.Dispose();
        return Task.CompletedTask;
    }
}


