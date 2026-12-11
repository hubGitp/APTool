using System.IO.Pipes;
using System.Text.Json.Nodes;
using XingYuan.Core;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Hosting;
using XingYuan.Core.Input;
using XingYuan.Core.Ipc;
using XingYuan.Core.Logging;
using XingYuan.Core.Replay;
using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;
using XingYuan.Worker.Modules;
using XingYuan.Worker.Localization;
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
    private readonly IRunLedgerStore _rawStore;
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
    private static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(1);

    private readonly CaptureController _capture;
    private readonly RecordingController _recording;
    private readonly ReplayController _replay;
    private readonly DiagnosticsController _diagnostics;
    private readonly TaskLauncher _tasks;
    private readonly LongCommandDispatcher _longCommands;
    private readonly DiagnosticsCollector _collector;
    private readonly InterruptionGate _gate;
    private readonly ObserveHost _observe;
    /// <summary>定位器宿主：没标定/没底图时 Available=false，位置能力整体关闭（fail-closed）。</summary>
    private readonly LocatorHost _locator;
    /// <summary>3-4：历史库门面（按会话作用域懒创建；切档案即换实例）。</summary>
    private HistoryApi? _history;

    /// <summary>本次会话身份（3-6 1B）：随 hello/心跳报出去，每条命令逐字段核对。</summary>
    private readonly SessionIdentity _session;
    /// <summary>目标窗口绑定：句柄 + 进程号 + 进程创建时间，专挡句柄复用。</summary>
    private readonly WindowBinding _window;

    public WorkerHost(
        AgentLog log, string dataDirectory, HeldKeyStore? heldKeys = null, bool includeSelfTest = true,
        string storeKind = RunLedgerKinds.Default, SessionIdentity? session = null)
    {
        _log = log;
        _heldKeys = heldKeys;
        // 缺省＝默认档案：老调用点不传身份时行为一字不变。
        _session = session ?? SessionIdentity.Default;
        _window = new WindowBinding(log);

        // 录制是 GB 级素材：启动时只保留最近 10 段，别让回放功能把用户盘塞满
        var pruned = RecordingHousekeeping.Prune(dataDirectory);
        if (pruned > 0) log.Info($"已清理 {pruned} 段旧录制");

        // 1-9：运行台账默认落 SQLite（WAL）；--store=jsonl 是回退通道，旧 runs/*.jsonl 首次启动一次性导入。
        var opened = RunLedgerStores.Open(log, dataDirectory, storeKind);
        _rawStore = opened.Store;
        // 0-7：运行台账外面包一层遥测，步骤一落盘就同时进时间线（运行器完全不用改）
        _collector = new DiagnosticsCollector();
        _store = new TelemetryRunStore(_rawStore, _collector);
        // 磁盘为准：进程重启后“跑过哪些步”只能从台账里读回来（内存增量只覆盖本次进程）。
        var rebuilt = opened.Report;
        var storeLine = $"run store: {_rawStore.Info.Describe()} rebuilt runs={rebuilt.Runs} in {rebuilt.ElapsedMs}ms";
        if (opened.Degraded is not null || rebuilt.Slow) log.Warn(storeLine); else log.Info(storeLine);
        if (rebuilt.BadLines > 0) log.Warn(rebuilt.Describe());
        _runner = new TaskRunner(log);
        _switcher = new CaptureSwitcher(new BitBltFrameSource());
        _input = new InputArbiter(new SendInputBackend(heldKeys));
        _gate = new InterruptionGate(log);

        // 观察会话：锚点缺失 / 为空时不启动，采集与任务一字不变（识别是增量能力，不是依赖）。
        var observer = ObserveHost.LoadObserver(log, Path.Combine(AppContext.BaseDirectory, "anchors.json"));
        _locator = LocatorHost.Create(log, AppContext.BaseDirectory, observer?.Anchors);
        _observe = new ObserveHost(log, _switcher, _gate, _state, _collector, observer, _locator);
        // 换源前统一先停观察线程：CaptureController、回放换帧源、关机三条路径共享同一条时序。
        _switcher.BeforeSwap = _observe.Stop;

        _capture = new CaptureController(log, _switcher, _state, _pause) { Observe = _observe };
        _recording = new RecordingController(log, _switcher, _input, dataDirectory);
        _replay = new ReplayController(
            log, _switcher, _input, _store, _runner, _catalog, _state, _pause, _ownership, dataDirectory,
            () => _recording.LastPublishedSeq,
            () => _recording.RecordingDirectory,
            _shutdown.Token);
        _diagnostics = new DiagnosticsController(
            log, _switcher, _collector, _input, heldKeys, _state, dataDirectory, _rawStore, StateJson,
            () => _recording.IsRecording);
        _tasks = new TaskLauncher(
            log, _switcher, _capture, _runner, _catalog, _store, _rawStore, _input, _state, _pause, _ownership,
            // 闸门只在“有人能开它”时才接进去：观察会话不可用时（锚点缺失/为空）没人会调 Open，
            // 接进来就等于把每次失焦变成「等满上限再失败」。退回 1-2 之前的行为（守门拒发直接失败）。
            _observe.Available ? _gate : null, () => _observe.Latest,
            // 真 provider：够新（300ms）且够可靠（置信度 ≥0.6 且非 unknown）才给坐标，
            // 其余一律 Unknown —— 与 1-8 之前 TaskContext 的行为逐字一致（不静默返回 0）。
            () =>
            {
                if (_pause.IsPaused || _gate.IsClosed) return PositionSnapshot.Unknown;
                _locator.TryPosition(out var snapshot, Clock.NowTicks());
                return snapshot;
            },
            dataDirectory);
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
        // 冒烟只验帧、不发输入，是产品功能：常驻注册（App 的「冒烟」按钮靠它）。
        _catalog.Add(new CaptureSmokeModule());
        // 自动拾取是产品功能（实时辅助），与冒烟同等常驻：模板缺失时它自己报 templates-missing，
        // 不会注册失败；只有在真要点的时候才需要 interact.json。
        _catalog.Add(new PickupModule());
        _catalog.Add(new DialogModule());
        // 1-6 登录/领奖/邮件/商城：锚点是 synthetic 占位时它自己报 daily-controls-missing，
        // 不真点；台账记在数据目录的 daily-ledger.jsonl，一天一块只领一次。
        _catalog.Add(new DailyModule());
        // 2-6 采集/挖矿/砍树、2-7 战斗模板同样常驻：参数缺失时它们自己报 target-missing / state-unconfigured，
        // 不会静默落回别的任务，也不需要真机模板才能注册。
        _catalog.Add(new GatherModule());
        // 1-7 传送全流程：唯一一条不可逆任务，参数/锚点/模板/包缺失时自己报具名原因，
        // 不靠真机数据才能注册（注册失败的模块会让 catalog 静默少一项）。
        _catalog.Add(new TeleportModule());
        _catalog.Add(new CombatModule());
        if (!includeSelfTest)
        {
            _log.Info("自测任务未注册（--selftest off）");
            return;
        }

        // 两个自测任务图默认开启（集成场景靠它们跑）：demo.actions 会绕开前台守门真发鼠标事件。
        _catalog.Add(new CaptureLongRunModule());
        _catalog.Add(new DemoActionsModule());

    }
    public string State => _state.Value;

    /// <summary>本 Worker 的会话身份（App 用它核对「连的是哪个档案的后端」）。</summary>
    public SessionIdentity Session => _session;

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
                    "AzurPromilia.exe",
                    _session.ToJson()), _shutdown.Token).ConfigureAwait(false);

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

                    // Stop 要等收尾：回包即代表在途长命令与任务已让出帧源与输入，排队的 StartTask 自然落在其后。
                    if (message.Method == Methods.Stop)
                    {
                        var stopped = await StopAsync(message).ConfigureAwait(false);
                        await WriteLockedAsync(stream, writeLock, stopped, _shutdown.Token).ConfigureAwait(false);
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
                    WireMessage.Heartbeat(
                        stats.Fps, stats.DroppedFrames, stats.Mode.ToString(), _state.Value, _observe.SceneName,
                        _observe.Capability),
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
            // 3-6 1B：先核身份再执行。身份不符一律不执行——回具名原因，App 据此重连或改投别的后端。
            var identityReason = _session.Validate(command.Data);
            if (identityReason is not null)
            {
                _log.Warn($"拒绝命令 {command.Method}：{identityReason}");
                return WireMessage.Reply(command.RequestId, false, identityReason);
            }

            switch (command.Method)
            {
                case Methods.StartTask:
                    // 3-6 1B：只有真找到游戏窗口时才过「窗口绑定 + 三态能力」闸门。
                    // handle == 0 表示没有游戏窗口（无头冒烟/自测），那条路径必须逐字保持原行为。
                    var handle = _tasks.GameHandle;
                    if (handle != 0)
                    {
                        var bind = _window.TryBind(handle, out var bindReason) ? _window.Check(handle) : bindReason;
                        if (bind is not null) return WireMessage.Reply(command.RequestId, false, bind);
                        // 用「启动准入」而不是「现在能不能发键」：停过任务后采集本来就停了，
                        // 按后者判会把 Stop → 再 StartTask 永久堵死（任务自己会重新拉起采集）。
                        var capability = _observe.Capability;
                        if (!SessionCapability.AllowsStartTask(capability))
                        {
                            return WireMessage.Reply(command.RequestId, false, $"capability-{capability.Wire}:{capability.Reason}");
                        }
                    }

                    return _tasks.Start(command);
                case Methods.InputProbe:
                    // 60fps 回读窗口量级，与诊断导出同时到达时不该被单飞挡回 busy。
                    return _diagnostics.InputProbe(command);
                case Methods.QueryState:
                    return WireMessage.Reply(command.RequestId, true, null, StateJson());
                case Methods.SetConfig:
                    return _capture.SetConfig(command, _tasks.GameHandle);
                case Methods.SetGameWindow:
                    return HandleSetGameWindow(command);
                case Methods.Pause:
                    return _capture.SetPaused(true, command);
                case Methods.Resume:
                    // 没有在跑的任务就落回空闲：暂停中收工的任务会把状态留在 paused，
                    // 继续后写成 running 会让之后每次 StartTask 都 busy（界面计划第十节第一条）。
                    return _capture.SetPaused(false, command, _tasks.CurrentTask is not null);
                case Methods.CapturePreview:
                    // 只回“尺寸/格式/帧龄 + ROI 通道均值”，不回原图字节：
                    // 4MB 的 JSON 管道塞不下整帧，而验收真正需要的是“颜色与几何对不对”。
                    return _capture.Preview(command);
                case Methods.HistoryStage:
                {
                    // 首块必须带令牌（档案/服区/代次/条数/摘要）；之后各块只带序号与载荷。
                    var data = command.Data;
                    var chunkIndex = data?["chunkIndex"]?.GetValue<int>() ?? -1;
                    HistoryStageDeclaration? declaration = null;
                    if (chunkIndex == 0)
                    {
                        declaration = new HistoryStageDeclaration(
                            _session.Scope,
                            _session.Generation,
                            data?["expectedCount"]?.GetValue<int>() ?? 0,
                            data?["digest"]?.GetValue<string>() ?? string.Empty,
                            data?["sourceNamespace"]?.GetValue<string>() ?? "json-v1");
                    }

                    var staged = History().Stage(
                        data?["batchId"]?.GetValue<string>() ?? string.Empty,
                        chunkIndex,
                        data?["payload"]?.GetValue<string>() ?? string.Empty,
                        declaration);
                    return staged.Ok
                        ? WireMessage.Reply(command.RequestId, true, null, new JsonObject
                        {
                            ["receivedChunks"] = staged.ReceivedChunks,
                            ["stagedBytes"] = staged.StagedBytes,
                        })
                        : WireMessage.Reply(command.RequestId, false, staged.Reason);
                }

                case Methods.HistoryCommit:
                {
                    var outcome = History().Commit(command.Data?["batchId"]?.GetValue<string>());
                    if (outcome.Status == HistoryCommitStatus.Rejected)
                    {
                        return WireMessage.Reply(command.RequestId, false, outcome.Reason);
                    }

                    return WireMessage.Reply(command.RequestId, true, null, new JsonObject
                    {
                        ["status"] = outcome.Status.ToString(),
                        ["written"] = outcome.Written,
                        ["skipped"] = outcome.Skipped,
                    });
                }

                case Methods.HistoryAbort:
                    History().Abort("history-stage-session-closed");
                    return WireMessage.Reply(command.RequestId, true);

                case Methods.HistoryRevoke:
                {
                    var batchId = command.Data?["batchId"]?.GetValue<string>() ?? string.Empty;
                    return History().Revoke(batchId, out var revokeReason)
                        ? WireMessage.Reply(command.RequestId, true)
                        : WireMessage.Reply(command.RequestId, false, revokeReason);
                }

                // 3-4「2C」：统计汇总与分页查询的形状在 HistoryWire 里（协议只在一处定义）；
                // 实例与写入链路共用 History()，切档案即换库。
                case Methods.HistorySummary:
                    return HistoryWire.Summary(command.RequestId, command.Data, History());

                case Methods.HistoryQuery:
                    return HistoryWire.Query(command.RequestId, command.Data, History());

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

    /// <summary>
    /// SetGameWindow：App 在顶栏弹层里明确指定的游戏窗口。校验存活与进程名后交给 TaskLauncher 记住，
    /// 之后 StartTask 的窗口解析优先用它（用户指定比自动评分更可信）。hwnd=0 清除覆盖。
    /// </summary>
    private WireMessage HandleSetGameWindow(WireMessage command)
    {
        var raw = command.Data?["hwnd"]?.ToString();
        nint parsed = 0;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            // 与 TaskLauncher.ResolveWindow 同一套解析口径：0x 前缀按十六进制，否则先十进制再十六进制兜底。
            var text = raw.Trim();
            var ok = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? nint.TryParse(text[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out parsed)
                : nint.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out parsed)
                  || nint.TryParse(text, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out parsed);
            if (!ok) parsed = 0;
        }

        if (parsed == 0)
        {
            _tasks.SetGameWindowOverride(0, string.Empty);
            return WireMessage.Reply(command.RequestId, true);
        }

        if (!Native.Win32.IsWindow(parsed))
        {
            return WireMessage.Reply(command.RequestId, false, "window-not-found");
        }

        // 进程名必须属于游戏：防止句柄指到别的进程，后续按键全部落进别人窗口。
        var processName = GameWindowFinder.ProcessNameOf(parsed);
        if (!GameWindowFinder.IsGameProcessName(processName))
        {
            var shown = processName.Length == 0 ? "(unknown)" : processName;
            _log.Warn($"set-game-window rejected: {shown} 不是游戏进程");
            return WireMessage.Reply(command.RequestId, false, "not-game-process");
        }

        var title = GameWindowFinder.Title(parsed);
        _tasks.SetGameWindowOverride(parsed, title);
        return WireMessage.Reply(command.RequestId, true, null, new JsonObject
        {
            ["hwnd"] = $"0x{parsed:X}",
            ["title"] = title,
        });
    }

    /// <summary>状态快照。字段清单已搬到 <see cref="StateSnapshot"/>：宿主只做接线，不再随字段变长。</summary>
    /// <summary>
    /// 3-4：历史库按**当前会话作用域**懒创建。切档案/换服区就是换实例：旧实例先丢暂存再关库，
    /// 否则上一个档案的未提交块会挂在磁盘上被别人捡走。
    /// </summary>
    private HistoryApi History()
    {
        if (_history is not null && AccountPaths.IsSameScope(_history.Scope, _session.Scope))
        {
            return _history;
        }

        _history?.Dispose();
        _history = new HistoryApi(_session.Scope, _log);
        var recovered = _history.RecoverOrphans(force: true);
        if (recovered > 0) _log.Info($"history api: 回收上一个进程留下的未提交暂存 {recovered} 份");
        return _history;
    }

    private JsonObject StateJson()
        => StateSnapshot.Build(_capture, _state, _pause, _heldKeys, _tasks, _input, _observe, _rawStore);

    /// <summary>Stop：取消 → 等在途收尾（上限 1 秒）→ 停录制与采集 → 抬键 → 置 idle → 回包。超时不失败，但回包带 settled=false 与谁没收完。</summary>
    private async Task<WireMessage> StopAsync(WireMessage command)
    {
        // 先推进所有权代次：在途任务/回放的 finally 从此没有资格再写状态字。
        _ownership.Invalidate();
        // 这两个 CancelAndWaitAsync 在返回 Task 之前就已同步 Cancel：收尾一开始它们就都收到取消，最后才等收摊。
        var longCommandTask = _longCommands.CancelAndWaitAsync(SettleBudget);
        var runTask = _tasks.CancelAndWaitAsync(SettleBudget);
        // 先等在途收摊，再收录制与采集。顺序反过来（先收录制）时，回放还占着假后端，
        // 录制装饰器还原必然失败，那条装饰器就永远留在输入链上。录制仍必须先于采集停。
        var wait = System.Diagnostics.Stopwatch.StartNew();
        var longCommand = await longCommandTask.ConfigureAwait(false);
        var run = await runTask.ConfigureAwait(false);
        wait.Stop();
        _recording.StopForShutdown();
        _capture.StopForShutdown();
        _input.ReleaseAllInputs();
        _tasks.RestoreInputIfDirty();
        _state.Set(WorkerState.Idle);
        var settled = longCommand.Settled && run.Settled;
        var pending = run.Pending ?? longCommand.Pending;
        if (!settled) _log.Error($"stop 未在 {SettleBudget.TotalMilliseconds:F0}ms 内收尾：pending={pending}（长命令 {longCommand.SettleMs}ms / 任务 {run.SettleMs}ms）");
        _log.Info($"stopped by request; settled={settled} waitMs={wait.ElapsedMilliseconds} pending={pending ?? "-"}; input released");
        return WireMessage.Reply(command.RequestId, true, null, new JsonObject
        {
            ["settled"] = settled,
            ["settleMs"] = (int)wait.ElapsedMilliseconds,
            ["pending"] = pending,
        });
    }

    /// <summary>F10 紧急停止：只做取消，不做清理以外的事情。</summary>
    public void EmergencyStop()
    {
        _log.Warn("emergency stop (F10)");
        var epoch = _ownership.Invalidate();
        _longCommands.Cancel();
        _tasks.CancelRun();
        _pause.Resume();
        _input.ReleaseAllInputs();
        var frames = _switcher.Current;
        frames.SetPaused(false);
        frames.Stop();
        // F10 同样等收尾（上限 1 秒）：它跑在自己的热键线程上，不占读循环。
        try { Task.WhenAll(_longCommands.CancelAndWaitAsync(SettleBudget), _tasks.CancelAndWaitAsync(SettleBudget)).GetAwaiter().GetResult(); }
        catch (Exception ex) { _log.Warn($"emergency stop 等待收尾异常：{ex.Message}"); }
        _tasks.RestoreInputIfDirty();
        _ownership.TryEnd(epoch, () => _state.Set(WorkerState.Idle));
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
        _observe.Dispose(); // 关机才真正结束观察线程（换源只解除武装，不重建线程）
        _locator.Dispose(); // 定位器跟着观察会话收摊，快照一并作废
        _switcher.Current.Dispose();
        _input.ReleaseAllInputs();
        _history?.Dispose();
        _rawStore.Dispose();
        return Task.CompletedTask;
    }
}
