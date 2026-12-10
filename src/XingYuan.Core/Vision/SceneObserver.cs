using XingYuan.Core.Capture;

namespace XingYuan.Core.Vision;

/// <summary>
/// 观察会话：把“现在在哪一屏”变成一个可随时读取的状态，而不是每次任务自己现算。
///
/// 它是纯状态机、不带线程（线程在 Worker 的 <c>ObserveHost</c>）：
/// - <see cref="Poll"/> 拉最新帧，<b>帧号没变就直接返回</b>——WGC 只在画面变化时出帧，
///   静止画面下每秒 Poll 十次全都该是空转，不能每次都重新算一遍 ZNCC；
/// - 帧号变了才交给 <see cref="SceneTracker"/> 做迟滞判定，一次 0.10ms 量级。
///
/// 放 Core 而不是 Worker，是为了测试能直接用假采集源驱动它（见冒烟第 17 组断言），
/// 不必先起真窗口。
/// </summary>
public sealed class SceneObserver
{
    private static readonly SceneObservation Unknown = new(SceneId.Unknown, 0, null, 0, false, 0);

    private readonly SceneTracker _tracker;
    private SceneObservation _current = Unknown;
    private long _lastSequence = -1;
    private long _polls;
    private long _observed;
    private long _skipped;

    public SceneObserver(SceneTracker tracker, int anchorCount = 0)
    {
        _tracker = tracker;
        AnchorCount = anchorCount;
    }

    public SceneTracker Tracker => _tracker;

    public SceneAnchorSet? Anchors { get; private init; }

    /// <summary>本次会话加载到的锚点总数（诊断与“锚点为空”的排障入口）。</summary>
    public int AnchorCount { get; }

    /// <summary>最近一次观察结论。<see cref="SceneId.Unknown"/> 表示“没认出来”，不是“没在看”。</summary>
    public SceneObservation Current => _current;

    public long Polls => Interlocked.Read(ref _polls);

    /// <summary>真正跑过识别的次数（帧号变了的次数）。</summary>
    public long Observed => Interlocked.Read(ref _observed);

    /// <summary>因为“帧号没变”被跳过的次数。它应该远大于 <see cref="Observed"/>，否则就是空转。</summary>
    public long Skipped => Interlocked.Read(ref _skipped);

    /// <summary>
    /// 加载锚点并建观察会话。锚点缺失 / 解析失败 / 一个锚点都没有一律返回 null + 原因：
    /// 调用方要据此**明确报错**，而不是静默失明（发布包里少了 anchors.json 是必须看得见的事故）。
    /// </summary>
    public static SceneObserver? TryCreate(string anchorsPath, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(anchorsPath) || !File.Exists(anchorsPath))
        {
            error = $"anchors-missing:{anchorsPath}";
            return null;
        }

        SceneAnchorSet set;
        try
        {
            set = SceneAnchorSet.Load(anchorsPath);
        }
        catch (Exception ex)
        {
            error = $"anchors-invalid:{ex.GetType().Name}:{ex.Message}";
            return null;
        }

        if (set.AnchorCount == 0)
        {
            error = "anchors-empty";
            return null;
        }

        return new SceneObserver(new SceneTracker(new SceneClassifier(set)), set.AnchorCount) { Anchors = set };
    }

    /// <summary>拉一帧做观察；返回当前结论（帧号没变时原样返回上一次的结论）。</summary>
    public SceneObservation Poll(IFrameSource source)
    {
        Interlocked.Increment(ref _polls);

        if (!source.TryGetLatest(out var lease)) return _current;

        // 帧没换就是同一幅画面：判定结论必然一样，重复算一遍只是白烧 CPU。
        if (lease.Meta.Sequence == _lastSequence)
        {
            lease.Dispose();
            Interlocked.Increment(ref _skipped);
            return _current;
        }

        _lastSequence = lease.Meta.Sequence;
        using var ctx = new FrameContext(lease);
        _current = _tracker.Observe(ctx);
        Interlocked.Increment(ref _observed);
        return _current;
    }

    /// <summary>清空迟滞状态（中断恢复后调用：中断前的“我在哪一屏”已经不可信）。</summary>
    public void Reset()
    {
        _tracker.Reset();
        _lastSequence = -1;
        _current = Unknown;
    }
}
