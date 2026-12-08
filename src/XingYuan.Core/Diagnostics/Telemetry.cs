using XingYuan.Core.Capture;
using XingYuan.Core.Frames;
using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;

namespace XingYuan.Core.Diagnostics;

/// <summary>
/// 一帧的遥测样本。只存元数据，**不存像素**：300 帧 1080p BGR24 是 1.8GB，
/// 进内存就是灾难；诊断包真正需要回答的是"这一帧是什么时候、在哪、多大、走完哪些阶段用了多久"。
/// </summary>
/// <param name="Rect">当时的客户区屏幕矩形（含 ROI 偏移）。窗口被拖动/缩放/DPI 变化是
/// "点击莫名偏了"的头号原因，没有这一维就只能知道"偏了"、不知道"什么时候开始偏"。</param>
public readonly record struct FrameSample(
    long Sequence,
    long AtTicks,
    DateTimeOffset Wall,
    double AgeMs,
    RectI Rect,
    PixelFormat Format,
    double CopyMs,
    double ReadbackMs,
    double PackMs,
    long TotalFrames,
    long DroppedFrames);

/// <summary>一步的遥测样本。`ElapsedMs` 由 RunStore 装饰器按"同一 stepId 上一次开始"算；
/// `FrameSequence` 是记账那一刻采集侧的最新帧号——有了它，"第 3 步点歪了"能直接跳到那一步看到的画面。</summary>
public readonly record struct StepSample(
    long AtTicks,
    DateTimeOffset Wall,
    long FrameSequence,
    string RunId,
    string StepId,
    TaskRunStatus Status,
    string? Detail,
    double ElapsedMs);

/// <summary>
/// 固定容量的环形缓冲：满了就覆盖最旧的，内存恒定。
/// 用数组 + 头指针而不是 <c>ConcurrentQueue</c>：后者每写一条都可能分配节点，
/// 采样是 100Hz 的常驻路径，不能有持续分配。
/// </summary>
public sealed class RingBuffer<T>
{
    private readonly T[] _items;
    private readonly object _gate = new();
    private int _head;
    private int _count;

    public RingBuffer(int capacity)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _items = new T[capacity];
    }

    public int Capacity => _items.Length;

    public int Count
    {
        get { lock (_gate) return _count; }
    }

    public void Add(T item)
    {
        lock (_gate)
        {
            _items[_head] = item;
            _head = (_head + 1) % _items.Length;
            if (_count < _items.Length) _count++;
        }
    }

    /// <summary>按"最旧 → 最新"返回快照。导出路径上调用，不在高频路径里。</summary>
    public IReadOnlyList<T> Snapshot()
    {
        lock (_gate)
        {
            if (_count == 0) return Array.Empty<T>();
            var result = new T[_count];
            var start = (_head - _count + _items.Length) % _items.Length;
            for (var i = 0; i < _count; i++)
            {
                result[i] = _items[(start + i) % _items.Length];
            }

            return result;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_items);
            _head = 0;
            _count = 0;
        }
    }
}

/// <summary>
/// 遥测采集器：帧时间线 + 步骤时间线 + 最近一帧像素（供导出缩略图）。
/// 生命周期与 Worker 一致，不持有任何原生资源。
/// </summary>
public sealed class DiagnosticsCollector
{
    /// <summary>30fps 下约 10 秒；够看"刚才那一段"发生了什么，又不至于让包变大。</summary>
    public const int FrameCapacity = 300;
    public const int StepCapacity = 300;

    private readonly RingBuffer<FrameSample> _frames = new(FrameCapacity);
    private readonly RingBuffer<StepSample> _steps = new(StepCapacity);
    private long _lastSequence = -1;

    public IReadOnlyList<FrameSample> Frames => _frames.Snapshot();

    public IReadOnlyList<StepSample> Steps => _steps.Snapshot();

    /// <summary>最近一次采到的帧号。步骤记账时带上它，帧与步就有了确定对应，不用靠墙钟猜。</summary>
    public long LastSequence => Interlocked.Read(ref _lastSequence);

    public void AddFrame(FrameSample sample)
    {
        _frames.Add(sample);
        Interlocked.Exchange(ref _lastSequence, sample.Sequence);
    }

    public void AddStep(StepSample sample)
    {
        _steps.Add(sample);
    }

    /// <summary>清空两条时间线（导出后想"从此刻重新算"时用；目前只在单测里用）。</summary>
    public void Clear()
    {
        _frames.Clear();
        _steps.Clear();
        Interlocked.Exchange(ref _lastSequence, -1);
    }
}

/// <summary>
/// 给 <c>IRunStore</c> 套一层：原样转发给落盘实现，同时往步骤环里记一条。
/// 之所以用装饰器而不是改 <c>TaskRunner</c>：运行器的步骤流已经全部收敛到
/// <c>ReportStep</c>/<c>Checkpoint</c> 两个入口，包一层就够，将来换 SQLite 也照样被记录。
/// </summary>
public sealed class TelemetryRunStore : IRunStore
{
    private readonly IRunStore _inner;
    private readonly DiagnosticsCollector _collector;
    private readonly Dictionary<string, long> _stepStartedTicks = new(StringComparer.Ordinal);

    public TelemetryRunStore(IRunStore inner, DiagnosticsCollector collector)
    {
        _inner = inner;
        _collector = collector;
    }

    public void RunStarted(string taskId, string runId)
    {
        _stepStartedTicks.Clear();
        _inner.RunStarted(taskId, runId);
    }

    public void Step(string runId, string stepId, TaskRunStatus status, string? detail = null)
    {
        _inner.Step(runId, stepId, status, detail);

        var now = Clock.NowTicks();
        var elapsedMs = 0.0;
        lock (_stepStartedTicks)
        {
            // "Running" 这一条是进度通知，不是结果；以它作为计时起点，后续结果条目带上耗时。
            if (status == TaskRunStatus.Running)
            {
                _stepStartedTicks[stepId] = now;
            }
            else if (_stepStartedTicks.TryGetValue(stepId, out var started) && started != 0)
            {
                elapsedMs = Clock.TicksToMs(now - started);
            }
        }

        _collector.AddStep(new StepSample(now, DateTimeOffset.Now, _collector.LastSequence, runId, stepId, status, detail, Math.Round(elapsedMs, 1)));
    }

    public void RunFinished(string runId, TaskRunStatus status, string? error = null)
    {
        _inner.RunFinished(runId, status, error);
        lock (_stepStartedTicks) _stepStartedTicks.Clear();
    }

    public IReadOnlyList<StepCheckpoint> LoadCheckpoints(string runId) => _inner.LoadCheckpoints(runId);
}
