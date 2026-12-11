using System.Text.Json.Nodes;
using XingYuan.Core;
using XingYuan.Core.Capture;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Hosting;
using XingYuan.Core.Logging;
using XingYuan.Core.Replay;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;
using XingYuan.Worker.Localization;
using XingYuan.Worker.Native;

namespace XingYuan.Worker;

/// <summary>
/// 观察会话的线程宿主：一条常驻的 100ms 线程，每拍做两件事——跑场景观察、跑中断判定。
///
/// 为什么两件事一条线程：它们读的是同一份 <see cref="CaptureStats"/> 与同一个窗口句柄，
/// 拆成两条线程只会让“画面静止”和“窗口没了”这两个判据在不同时刻被取样，结论自相矛盾。
/// 判定逻辑本身在 <see cref="InterruptDetector"/>（拆出去是为了守住文件行数红线）。
///
/// 线程是**常驻一条**、只切“武装”标志的：`new Thread` 每次都要占一个 OS 线程句柄，
/// 而句柄要等 Thread 对象被 GC 才关；切采集模式一次是两次换源，实测“每轮重建线程”会
/// 每轮涨 +15 句柄（capture.leak 门禁抓到的就是这个）。挂一晚上就会把句柄吃光。
/// </summary>
internal sealed class ObserveHost : IDisposable
{
    private readonly AgentLog _log;
    private readonly CaptureSwitcher _switcher;
    private readonly InterruptDetector _detector;
    private readonly DiagnosticsCollector? _collector;
    private readonly SceneObserver? _observer;
    private readonly LocatorHost? _locator;

    private readonly object _gateLock = new();
    private readonly ManualResetEventSlim _idle = new(true);
    private Thread? _thread;
    private CancellationTokenSource? _cts;
    private volatile bool _armed;

    /// <summary>当前绑定的目标窗口句柄（0 = 没有窗口）。Start 记入，Stop/Dispose 清零。</summary>
    private nint _handle;

    private SceneObservation _scene = new(SceneId.Unknown, 0, null, 0, false, 0);
    private string _lastLoggedScene = string.Empty;
    private long _faultWarnings;

    public ObserveHost(
        AgentLog log,
        CaptureSwitcher switcher,
        InterruptionGate gate,
        WorkerState state,
        DiagnosticsCollector? collector,
        SceneObserver? observer,
        LocatorHost? locator = null)
    {
        _log = log;
        _switcher = switcher;
        _detector = new InterruptDetector(gate, state);
        _collector = collector;
        _observer = observer;
        _locator = locator;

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
    /// 三态能力（3-6 1B）：采样「有窗口 / 前台 / 最小化 / 采集在跑」四个布尔值，判定交给纯函数
    /// <see cref="SessionCapability.Evaluate"/>。心跳与 StartTask 闸门读同一个结论，不各判一套。
    /// </summary>
    public CapabilityState Capability
    {
        get
        {
            var handle = _handle;
            var hasWindow = handle != 0 && Win32.IsWindow(handle);
            var minimized = handle != 0 && Win32.IsIconic(handle);
            // 窗口都没了就不必再问前台：少一次 GetForegroundWindow，也不会读到别的程序。
            var foreground = hasWindow && GameWindowFinder.IsForeground(handle);
            return SessionCapability.Evaluate(hasWindow, foreground, minimized, _switcher.Current.IsRunning);
        }
    }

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

    /// <summary>采集起来之后调：绑定目标窗口并武装观察。线程常驻，不随换源重建。</summary>
    public void Start(nint handle)
    {
        lock (_gateLock)
        {
            _detector.Bind(handle);
            _handle = handle;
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
    /// </summary>
    public void Stop()
    {
        lock (_gateLock)
        {
            _armed = false;
            _handle = 0;
            _detector.Unbind();
        }

        if (!_idle.Wait(TimeSpan.FromMilliseconds(500)))
        {
            _log.Warn("观察线程 500ms 内没退出当前这一拍（它只做一次 Poll，通常意味着正在跑识别）");
        }
        lock (_gateLock)
        {
            if (_armed) return;
            _observer?.Reset();
            _scene = new SceneObservation(SceneId.Unknown, 0, null, 0, false, 0);
            _locator?.Reset();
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
            _detector.Unbind();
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
            // “读武装标志”与“清 idle 标记”必须在同一把锁里：否则 Stop 可能看到 idle 还是置位态
            // 就返回，而线程紧接着才进 Tick() 去 poll 一个即将被释放的帧源（评审 1-2 第 S3 条）。
            var runTick = false;
            lock (_gateLock)
            {
                if (_armed)
                {
                    _idle.Reset();
                    runTick = true;
                }
            }

            if (runTick)
            {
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

        // 暂停只该停“识别”（采集本来就停了，没有新帧可看），中断判定照跑：
        // 闸门可能是暂停前就关上的，恢复要等采集重新出帧，判定不能停。
        if (_detector.Evaluate(source))
        {
            // 中断前的“我在哪一屏”已经不可信：清掉迟滞状态，重新认。
            _observer?.Reset();
            _locator?.Reset();
            _scene = new SceneObservation(SceneId.Unknown, 0, null, 0, false, 0);
            _lastLoggedScene = string.Empty;
        }

        if (_detector.IsBlocked)
        {
            _locator?.Reset();
            return;
        }

        Observe(source);
        _locator?.Submit(source, _scene);
    }

    private void Observe(IFrameSource source)
    {
        if (_observer is null) return;
        if (source is ReplayFrameSource) return;

        var observation = _observer.Poll(source);
        _scene = observation;
        var name = observation.Scene.ToString();
        // 只在“稳定切换”时记一条：迟滞期内的来回抖动不该刷台账。
        if (!observation.Stable || name == _lastLoggedScene) return;
        _lastLoggedScene = name;

        _log.Info($"场景切换：{name}（conf={observation.Confidence:F2} anchor={observation.Anchor ?? "-"}）");
        // 走现成的步骤时间线，不新造样本类型。RunId 留空：这一行不属于任何任务运行，
        // 写 "observe" 会造出一个“不存在的 run”，按 runId 对齐台账的分析会失效（评审 1-2 第 S4 条）。
        _collector?.AddStep(new StepSample(
            Clock.NowTicks(),
            DateTimeOffset.Now,
            observation.Sequence,
            string.Empty,
            $"scene:{name}",
            TaskRunStatus.Succeeded,
            $"conf={observation.Confidence:F2} anchor={observation.Anchor ?? "-"}",
            0));
    }


    /// <summary>QueryState 与诊断包 state.json 的场景 / 中断字段（WorkerHost 只负责并进结果）。</summary>
    public JsonObject Describe()
    {
        var capability = Capability;
        var json = new JsonObject
        {
            ["sceneAvailable"] = Available,
            ["scene"] = Available ? _scene.Scene.ToString() : "unknown",
            ["sceneConfidence"] = Math.Round(_scene.Confidence, 3),
            ["sceneStable"] = _scene.Stable,
            ["sceneAnchors"] = _observer?.AnchorCount ?? 0,
            ["observePolls"] = _observer?.Polls ?? 0,
            ["observeSkipped"] = _observer?.Skipped ?? 0,
            // 3-6 1B：三态能力与绑定状态。字段名与心跳里的一致，排障时两处能直接对上。
            ["capability"] = capability.Wire,
            ["capabilityReason"] = capability.Reason,
            ["windowBound"] = _handle != 0,
        };

        foreach (var pair in _detector.DescribeFields())
        {
            json[pair.Key] = pair.Value?.DeepClone();
        }

        if (_locator is not null)
        {
            foreach (var pair in _locator.Describe())
            {
                json[pair.Key] = pair.Value?.DeepClone();
            }
        }

        return json;
    }
}
