using XingYuan.Core;
using XingYuan.Core.Capture;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Logging;
using XingYuan.Core.Replay;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;
using XingYuan.Worker.Native;

namespace XingYuan.Worker;

/// <summary>
/// 观察线程：一条 100ms 的线程同时干两件事——跑观察会话（“现在在哪一屏”）、判中断（“环境还能不能用”）。
///
/// 为什么两件事一条线程：它们读的是同一份 <see cref="CaptureStats"/> 与同一个窗口句柄，
/// 拆成两条线程只会让“画面静止”和“窗口没了”这两个判据在不同时刻被取样，结论自相矛盾。
///
/// 判定口径（这是 1-2 的核心，写清楚免得后人再猜）：
/// - <b>只有“没有新帧”不算中断</b>：WGC 只在画面变化时出帧，静止画面本来就是 0 新帧；
/// - <c>IsIconic</c>（最小化）/ <c>!IsWindow</c>（窗口没了）是明确的故障，<b>立刻关闸</b>——
///   静止画面永远不会让窗口最小化，所以这里不需要再等 2 秒确认；
/// - 采集侧自报故障（<see cref="CaptureFailure"/>）且已 2 秒没有新帧，才判 <c>capture:xxx</c>；
/// - 恢复要同时满足“窗口在前台”+“有一帧新鲜的”，连续 2 次（约 200ms）才开闸，
///   避免前台抖动把闸门来回开关。
/// </summary>
internal sealed class ObserveHost : IDisposable
{
    /// <summary>采集侧自报故障后，多久没有新帧才算中断（≈60 帧间隔，远大于 400ms 的帧龄上限）。</summary>
    private const double InterruptionFrameAgeMs = 2000;

    /// <summary>“有一帧新鲜的”的口径与任务的帧龄判断保持一致。</summary>
    private const double FreshFrameAgeMs = 400;

    private readonly AgentLog _log;
    private readonly CaptureSwitcher _switcher;
    private readonly InterruptionGate _gate;
    private readonly WorkerState _state;
    private readonly DiagnosticsCollector? _collector;
    private readonly SceneObserver? _observer;

    private readonly object _gateLock = new();
    private Thread? _thread;
    private CancellationTokenSource? _cts;
    private nint _handle;
    /// <summary>
    /// 从发布目录加载锚点并建观察会话。加载失败只记 ERROR 并返回 null——
    /// 采集与任务不受影响，但状态里 <c>sceneAvailable</c> 会是 false，排障时一眼能看出来。
    /// </summary>
    internal static SceneObserver? LoadObserver(AgentLog log, string anchorsPath)
    {
        var observer = SceneObserver.TryCreate(anchorsPath, out var error);
        if (observer is null)
        {
            log.Error($"锚点加载失败：{error}（sceneAvailable=false，观察会话不启动；采集与任务照常）");
        }

        return observer;
    }
    private int _healthyTicks;
    /// <summary>关闸那一刻的采集帧数水位（-1 表示闸门是开着的）。恢复判据用它，而不是 400ms 帧龄。</summary>
    private long _framesAtClose = -1;
    /// <summary>是否已武装（采集正在跑）。线程常驻一条，只切这个标志，不重建线程。</summary>
    private volatile bool _armed;
    /// <summary>线程已经退出当前这一拍。Stop 等它，之后调用方才会去 Dispose 帧源。</summary>
    private readonly ManualResetEventSlim _idle = new(true);
    private SceneObservation _scene = new(SceneId.Unknown, 0, null, 0, false, 0);
    private string _lastLoggedScene = string.Empty;
    private long _faultWarnings;

    public ObserveHost(
        AgentLog log,
        CaptureSwitcher switcher,
        InterruptionGate gate,
        WorkerState state,
        DiagnosticsCollector? collector,
        SceneObserver? observer)
    {
        _log = log;
        _switcher = switcher;
        _gate = gate;
        _state = state;
        _collector = collector;
        _observer = observer;

        if (observer is null)
        {
            // 具体原因（缺文件 / 解析失败 / 锚点为空）由 LoadObserver 记一条 ERROR，这里只留一句结论。
            _log.Warn("观察会话未启动：sceneAvailable=false（采集与任务照常）");
        }
        else
        {
            _log.Info($"观察会话就绪：{observer.AnchorCount} 个锚点");
        }
    }

    /// <summary>锚点是否可用。false 时 <see cref="Describe"/> 里的 scene 字段一律 unknown。</summary>
    public bool Available => _observer is not null;

    public SceneObservation Latest => _scene;

    /// <summary>心跳用的场景名（与 <see cref="SceneId"/> 同名，App 负责翻成中文）。</summary>
    public string SceneName => _scene.Scene.ToString();

    /// <summary>
    /// 采集起来之后调：绑定目标窗口并“武装”观察。
    ///
    /// 线程是**常驻一条**的，不随换源重建：每次 `new Thread` 都要占一个 OS 线程句柄，
    /// 而句柄只有等这个 Thread 对象被 GC 才关。切采集模式一次就是两次换源，
    /// 实测每轮 +15 句柄线性增长（capture.leak 门禁抓到的就是这个）——这类“靠 GC 收尾”的
    /// 资源在真机上挂一晚上就会把句柄吃光。所以这里只切“武装”标志。
    /// </summary>
    public void Start(nint handle)
    {
        if (_observer is null) return;

        lock (_gateLock)
        {
            _handle = handle;
            _healthyTicks = 0;
            _framesAtClose = -1; // 新的一次采集：水位重新数
            _armed = true;
            if (_thread is not null) return;

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _thread = new Thread(() => Loop(token))
            {
                IsBackground = true,
                Name = "xingyuan-observe",
            };
            _thread.Start();
        }
    }

    /// <summary>
    /// 采集停止前调：解除武装并等正在跑的那一拍结束（最长 500ms），
    /// 之后调用方才会去 Stop/Dispose 帧源——顺序反了会 poll 到已释放对象。
    /// 线程本身留着复用，不在热路径上创建/销毁。
    /// </summary>
    public void Stop()
    {
        lock (_gateLock)
        {
            _armed = false;
            _handle = 0;
        }

        if (!_idle.Wait(TimeSpan.FromMilliseconds(500)))
        {
            _log.Warn("观察线程 500ms 内没退出当前这一拍（它只做一次 Poll，通常意味着正在跑识别）");
        }
    }

    /// <summary>真正结束线程（关机路径用）。</summary>
    public void Dispose()
    {
        Thread? thread;
        CancellationTokenSource? cts;
        lock (_gateLock)
        {
            _armed = false;
            _handle = 0;
            thread = _thread;
            cts = _cts;
            _thread = null;
            _cts = null;
        }

        if (thread is null) return;
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已经被别的路径取消过，终止信号是幂等的
        }

        if (!thread.Join(TimeSpan.FromSeconds(2)))
        {
            _log.Warn("观察线程 2s 未退出（它只做 100ms 轮询，通常意味着正在跑一次识别）");
        }

        cts?.Dispose();
    }

    private void Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (_armed)
            {
                _idle.Reset();
                try
                {
                    Tick();
                }
                catch (Exception ex)
                {
                    // 换源竞态下 Snapshot 可能撞上刚被 Dispose 的旧源；一次瞬态异常不能把观察线程永久带走。
                    if (Interlocked.Increment(ref _faultWarnings) <= 3)
                    {
                        _log.Warn($"观察线程单次异常（继续）：{ex.GetType().Name}: {ex.Message}");
                    }
                }
                finally
                {
                    _idle.Set();
                }
            }


            try
            {
                if (ct.WaitHandle.WaitOne(100)) return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
        }
    }

    private void Tick()
    {
        var source = _switcher.Current;
        if (!source.IsRunning) return;
        if (_state.Is(WorkerState.Replaying)) return; // 回放换的是假帧源，与真实窗口无关，不判中断

        // 暂停只该停“识别”（采集本来就停了，没有新帧可看），不能连中断检测一起停：
        // 闸门是全局单例，任务可能正挂在「等回来」上，而暂停只在节点边界生效，救不了它。
        if (!_state.Is(WorkerState.Paused)) Observe(source);
        Detect(source);
    }

    private void Observe(IFrameSource source)
    {
        if (_observer is null) return;
        if (source is ReplayFrameSource) return;

        var observation = _observer.Poll(source);
        if (observation.Scene == _scene.Scene && observation.Stable == _scene.Stable) return;

        _scene = observation;
        var name = observation.Scene.ToString();
        if (name == _lastLoggedScene) return;
        _lastLoggedScene = name;

        _log.Info($"场景切换：{name}（conf={observation.Confidence:F2} anchor={observation.Anchor ?? "-"}）");
        // 走现成的步骤时间线：steps.csv 里就是一行，不新造样本类型（诊断包照着老口径读）。
        _collector?.AddStep(new StepSample(
            Clock.NowTicks(),
            DateTimeOffset.Now,
            observation.Sequence,
            "observe",
            $"scene:{name}",
            TaskRunStatus.Succeeded,
            $"conf={observation.Confidence:F2} anchor={observation.Anchor ?? "-"}",
            0));
    }

    private void Detect(IFrameSource source)
    {
        var handle = _handle;
        if (handle == 0) return;

        if (!Win32.IsWindow(handle))
        {
            _healthyTicks = 0;
            _gate.Close("window-gone");
            return;
        }

        if (Win32.IsIconic(handle))
        {
            _healthyTicks = 0;
            _gate.Close("minimized");
            return;
        }

        var stats = source.Snapshot();

        // 关闸时的“帧水位”：不管闸门是观察线程关的还是任务侧守门分流关的，都从这一帧往后数。
        // 恢复判据不能只认「400ms 内的新鲜帧」——WGC 只在画面变化时出帧，静止画面（加载页、
        // 站桩、暂停菜单）永远等不到新帧，那样任务会白等到上限才失败。判中断时不认「没新帧」，
        // 判恢复时也不该认：只要有「关闸之后产生的帧」，就说明画面确实回来了。
        if (_gate.IsClosed)
        {
            if (_framesAtClose < 0) _framesAtClose = stats.TotalFrames;
        }
        else
        {
            _framesAtClose = -1;
        }

        if (stats.LastFrameAgeMs > InterruptionFrameAgeMs && stats.LastFailure != CaptureFailure.None)
        {
            _healthyTicks = 0;
            _gate.Close($"capture:{stats.LastFailure}");
            return;
        }

        var foreground = GameWindowFinder.IsForeground(handle);
        var progressed = _framesAtClose >= 0 && stats.TotalFrames > _framesAtClose;
        var fresh = stats.TotalFrames > 0 && stats.LastFrameAgeMs <= FreshFrameAgeMs;
        if (!foreground || !(progressed || fresh))
        {
            _healthyTicks = 0;
            return;
        }
        if (++_healthyTicks < 2) return;
        _healthyTicks = 0;
        if (!_gate.IsClosed) return;

        _gate.Open();
        // 中断前的“我在哪一屏”已经不可信：清掉迟滞状态，重新认。
        _observer?.Reset();
        _scene = new SceneObservation(SceneId.Unknown, 0, null, 0, false, 0);
        _lastLoggedScene = string.Empty;
    }

    /// <summary>QueryState 与诊断包 state.json 的场景字段（WorkedHost 只负责并进结果）。</summary>
    public System.Text.Json.Nodes.JsonObject Describe()
    {
        var json = new System.Text.Json.Nodes.JsonObject
        {
            ["sceneAvailable"] = Available,
            ["scene"] = Available ? _scene.Scene.ToString() : "unknown",
            ["sceneConfidence"] = Math.Round(_scene.Confidence, 3),
            ["sceneStable"] = _scene.Stable,
            ["sceneAnchors"] = _observer?.AnchorCount ?? 0,
            ["interrupted"] = _gate.IsClosed,
            ["interruptReason"] = _gate.Reason,
            ["interruptForMs"] = Math.Round(_gate.ClosedForMs, 0),
            ["interruptGeneration"] = _gate.Generation,
            ["observePolls"] = _observer?.Polls ?? 0,
            ["observeSkipped"] = _observer?.Skipped ?? 0,
        };

        return json;
    }
}
