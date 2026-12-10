using System.Text.Json.Nodes;
using XingYuan.Core;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Hosting;
using XingYuan.Core.Input;
using XingYuan.Core.Ipc;
using XingYuan.Core.Logging;
using XingYuan.Core.Storage;
using XingYuan.Worker.Native;

namespace XingYuan.Worker;

/// <summary>
/// 诊断：帧时间线采样线程、输入零漂移探测、一键诊断包导出。
///
/// 采样线程原本住在 WorkerHost 里，但它的产出只服务诊断（帧时间线 + 诊断包），
/// 搬到一起后 WorkerHost 只剩“连接 / 分发 / 状态”。
/// </summary>
internal sealed class DiagnosticsController
{
    /// <summary>诊断时间线一次最多带多少条事件：够看「刚才那几分钟」，又不至于把包撑大。</summary>
    private const int TimelineLimit = 200;

    private readonly AgentLog _log;
    private readonly CaptureSwitcher _switcher;
    private readonly DiagnosticsCollector _diagnostics;
    private readonly InputArbiter _input;
    private readonly HeldKeyStore? _heldKeys;
    private readonly WorkerState _state;
    private readonly string _dataDirectory;
    private readonly Func<JsonObject> _stateJson;
    private readonly IRunLedgerStore _store;
    private readonly Func<bool> _isRecording;

    public DiagnosticsController(
        AgentLog log,
        CaptureSwitcher switcher,
        DiagnosticsCollector diagnostics,
        InputArbiter input,
        HeldKeyStore? heldKeys,
        WorkerState state,
        string dataDirectory,
        IRunLedgerStore store,
        Func<JsonObject> stateJson,
        Func<bool> isRecording)
    {
        _log = log;
        _switcher = switcher;
        _diagnostics = diagnostics;
        _input = input;
        _heldKeys = heldKeys;
        _state = state;
        _dataDirectory = dataDirectory;
        _store = store;
        _stateJson = stateJson;
        _isRecording = isRecording;
    }

    /// <summary>
    /// 0-7 采样线程：10ms 轮询、序号去重。只为“最近 10 秒发生了什么”留证据，
    /// 不订阅回调（采集源没有回调接口），也不拷像素（拷一帧 6MB、30fps 就是 180MB/s）。
    /// </summary>
    public void StartSampling(CancellationToken shutdown)
    {
        var thread = new Thread(() => SampleTelemetryLoop(shutdown)) { IsBackground = true, Name = "telemetry" };
        thread.Start();
    }

    private void SampleTelemetryLoop(CancellationToken shutdown)
    {
        long lastSequence = -1;
        long lastTotal = -1;
        var failures = 0;
        var warned = false;
        while (!shutdown.IsCancellationRequested)
        {
            try
            {
                // 每轮只读一次 Current：换源发生在管道线程，两次读可能拿到两个不同实现。
                var frames = _switcher.Current;
                if (frames.IsRunning)
                {
                    // 用“总帧数有没有变”做门闩，避免 100Hz 空转去租一帧：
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
                // 排障时“帧时间线为什么突然断了”必须能在日志里找到答案。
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

    /// <summary>
    /// 零漂移探测：发一次绝对移动（可选再点一下），再读回系统里真实的光标位置。
    /// 之所以在 Worker 里做而不是测试端做：只有 Worker 的 DPI/虚拟桌面上下文与真正发键时一致，
    /// 测试端读到的坐标可能被 DPI 虚拟化，测出来的偏差不能作数。
    /// </summary>
    public WireMessage InputProbe(WireMessage command)
    {
        if (_isRecording())
        {
            // 录制期间探虚拟光标会被录制线程照记进 actions.jsonl，回放哈希基线就废了。
            return WireMessage.Reply(command.RequestId, false, "busy: recording");
        }

        if (!_state.IsIdle)
        {
            return WireMessage.Reply(command.RequestId, false, $"busy: {_state.Value}");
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
    /// 一键导出诊断包。设计取舍：缩略图在“导出这一瞬间”抓（而不是持续缓存），
    /// 这样常态开销为零，代价是包里的图对应导出时刻而不是出错时刻——
    /// 但帧时间线记录了出错前后 10 秒的全部帧号，配合日志足够回溯。
    /// </summary>
    public WireMessage Export(WireMessage command)
    {
        var note = command.Data?["note"]?.ToString() ?? string.Empty;
        var includeFrame = command.Data?["includeFrame"]?.GetValue<bool>() ?? true;
        var mapRoot = command.Data?["mapRoot"]?.ToString();
        var frames = _switcher.Current;

        byte[]? image = null;
        var frameSequence = -1L;
        if (includeFrame)
        {
            try
            {
                if (frames.TryGetLatest(out var lease))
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

        // 正式目录放在它的同级：`...\XingYuan\diagnostics`，卸载时和 worker 一起清。
        // 自定义 --data 目录则放它自己下面：否则两个实例共用同一个 diagnostics，
        // 而 Prune 只留最近 20 个包——隔离实例会把对方的包删掉。
        var diagnosticsDirectory = DataDirectory.IsOfficial(_dataDirectory)
            ? Path.Combine(Path.GetDirectoryName(_dataDirectory) ?? _dataDirectory, "diagnostics")
            : Path.Combine(_dataDirectory, "diagnostics");

        try
        {
            // 同一份快照既进 state.json 也回给调用方：两次 _stateJson() 会得到两份不同时刻的事实。
            var snapshot = _stateJson();
            // 1-10：时间线优先查库（events 表跨重启也在，内存环重启即空）。读不到就退回内存步骤环。
            var events = _store.ReadRecentEvents(TimelineLimit);
            if (events.Count == 0) _log.Warn("diagnostics: 时间线读库为空，退回内存步骤环（metrics/steps.csv）");
            var result = DiagnosticsBundle.Create(new DiagnosticsRequest
            {
                OutputDirectory = diagnosticsDirectory,
                WorkerVersion = "0.0.1-phase0",
                Collector = _diagnostics,
                Events = events,
                State = snapshot,
                Log = _log,
                RecordingsDirectory = Path.Combine(_dataDirectory, "recordings"),
                Note = note,
                FrameImage = image,
                FrameSequence = frameSequence,
                // ROI 模式下这一帧只是客户区的一块，文件名标出来，免得被当成全屏画面
                FrameLabel = frames.Options.Region is null ? "full" : "roi",
                // 显示器/DPI 明细与地图库校验：都是"用户机器差异"证据。地图目录由 App 带过来，
                // 没带就写"跳过"的原因，不猜自己目录里的那份。
                Display = DiagnosticsDisplay.Build(),
                Library = DiagnosticsLibrary.Build(mapRoot),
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
                ["events"] = events.Count,
                // 1-10：把运行态存储自述一并回给 App——库损坏回退 JSONL 时，导出的包和界面读的是同一份事实。
                ["runStore"] = snapshot["runStore"]?.ToString(),
                ["storageFallback"] = snapshot["storageFallback"]?.ToString(),
            });
        }
        catch (Exception ex)
        {
            // 磁盘满/被杀软锁文件都走这里：必须回明确错误，不能把管道连接带崩
            _log.Error($"diagnostics export failed: {ex.Message}");
            return WireMessage.Reply(command.RequestId, false, $"diagnostics-write-failed:{ex.Message}");
        }
    }
}
