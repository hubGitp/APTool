using XingYuan.Core.Frames;

namespace XingYuan.Core.Vision;

/// <summary>一次跟踪结论。Stable 表示当前场景已经确认（不在切换确认期）。</summary>
public readonly record struct SceneObservation(
    SceneId Scene,
    double Confidence,
    string? Anchor,
    int Sequence,
    bool Stable,
    long ChangedAtSequence);

/// <summary>
/// 场景跟踪：单帧结论有抖动（过场动画、半透明弹窗），必须做迟滞。
/// - 新场景要连续 ConfirmFrames 帧命中才切；
/// - 当前场景连续 DropFrames 帧无命中才退回 Unknown；
/// - 黑屏/纯色直接判 Loading，且立即生效（任务必须马上停手，不能等两帧）。
/// </summary>
public sealed class SceneTracker
{
    private SceneId _current = SceneId.Unknown;
    private SceneId _candidate = SceneId.Unknown;
    private int _candidateCount;
    private int _missCount;
    private double _confidence;
    private string? _anchor;
    private long _changedAt;
    private readonly object _gate = new();

    public SceneTracker(SceneClassifier classifier, int confirmFrames = 2, int dropFrames = 3)
    {
        Classifier = classifier;
        ConfirmFrames = Math.Max(1, confirmFrames);
        DropFrames = Math.Max(1, dropFrames);
    }

    public SceneClassifier Classifier { get; }

    public int ConfirmFrames { get; }

    public int DropFrames { get; }

    public SceneId Current { get { lock (_gate) return _current; } }

    /// <summary>迟滞状态会被心跳线程与任务线程同时读：整段加锁，任何时刻读到的都是自洽的一帧结论。</summary>
    public SceneObservation Observe(FrameContext ctx)
    {
        lock (_gate) return ObserveCore(ctx);
    }

    private SceneObservation ObserveCore(FrameContext ctx)
    {
        var frame = ctx.Lease.Buffer;
        var sequence = ctx.Lease.Meta.Sequence;
        if (frame is null)
        {
            return Snapshot(SceneId.Unknown, sequence, stable: false);
        }

        if (!SceneHealth.IsUsable(frame, out _))
        {
            // 加载页不需要迟滞：一帧黑屏就该让任务停下。
            if (_current != SceneId.Loading)
            {
                _current = SceneId.Loading;
                _changedAt = sequence;
            }

            _candidate = SceneId.Unknown;
            _candidateCount = 0;
            _missCount = 0;
            _confidence = 1.0;
            _anchor = null;
            return Snapshot(_current, sequence, stable: true);
        }

        var match = Classifier.Classify(frame);

        // 有结构的加载页（带账号横幅的水晶页）走锚点判定，但语义和黑屏一样：立即停手，不等迟滞。
        if (match.Scene == SceneId.Loading)
        {
            if (_current != SceneId.Loading)
            {
                _current = SceneId.Loading;
                _changedAt = sequence;
            }

            _candidate = SceneId.Unknown;
            _candidateCount = 0;
            _missCount = 0;
            _confidence = match.Score;
            _anchor = match.Anchor;
            return Snapshot(_current, sequence, stable: true);
        }

        if (match.Scene == SceneId.Unknown)
        {
            _missCount++;
            if (_current is not (SceneId.Unknown or SceneId.Loading) && _missCount >= DropFrames)
            {
                _current = SceneId.Unknown;
                _changedAt = sequence;
                _confidence = 0;
                _anchor = null;
            }

            return Snapshot(_current, sequence, stable: _candidateCount > 0 ? false : _missCount == 0);
        }

        _missCount = 0;
        if (match.Scene == _current)
        {
            _candidate = SceneId.Unknown;
            _candidateCount = 0;
            _confidence = match.Score;
            _anchor = match.Anchor;
            return Snapshot(_current, sequence, stable: true);
        }

        if (match.Scene == _candidate)
        {
            _candidateCount++;
        }
        else
        {
            _candidate = match.Scene;
            _candidateCount = 1;
        }

        _confidence = match.Score;
        _anchor = match.Anchor;

        // 从 Unknown 起步时直接采纳：第一帧就该告诉任务“我在哪”，没有历史需要保护。
        if (_current == SceneId.Unknown || _candidateCount >= ConfirmFrames)
        {
            _current = _candidate;
            _changedAt = sequence;
            _candidate = SceneId.Unknown;
            _candidateCount = 0;
            return Snapshot(_current, sequence, stable: true);
        }

        return Snapshot(_current, sequence, stable: false);
    }

    public void Reset()
    {
        lock (_gate)
        {
            _current = SceneId.Unknown;
            _candidate = SceneId.Unknown;
            _candidateCount = 0;
            _missCount = 0;
            _confidence = 0;
            _anchor = null;
            _changedAt = 0;
        }
    }

    private SceneObservation Snapshot(SceneId scene, int sequence, bool stable)
        => new(scene, _confidence, _anchor, sequence, stable, _changedAt);
}
