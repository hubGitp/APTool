using XingYuan.Core.Capture;

namespace XingYuan.Worker;

/// <summary>
/// 采集源的唯一替换点。
///
/// 以前 <c>_frames</c> 在“启动采集 / 停采集 / 回放 / 关机”四处被直接赋值，
/// 每加一条“换源”逻辑都要重新推演另外三处的时序；采样线程还在另一条线程上读它。
/// 现在赋值只剩 <see cref="Swap"/> 一处，并带一个代次号方便排障。
/// </summary>
internal sealed class CaptureSwitcher
{
    private readonly object _gate = new();
    private volatile IFrameSource _frames;
    private int _generation;

    public CaptureSwitcher(IFrameSource initial)
    {
        _frames = initial ?? throw new ArgumentNullException(nameof(initial));
    }

    /// <summary>当前采集源。字段 volatile：采样线程必须看到最新实现，否则会一直盯着已释放的旧对象。</summary>
    public IFrameSource Current => _frames;

    /// <summary>换过几次源。查“帧时间线为什么断在这里”时，先看它有没有变。</summary>
    public int Generation => Volatile.Read(ref _generation);

    /// <summary>
    /// 换源前的钩子（1-2）：观察线程必须在旧源被 Stop/Dispose 之前停下来。
    /// 挂在换源这一处，所有换源路径（起采集、回放换帧源、关机）自动共享同一条时序，
    /// 不用每个调用方各记一遍——回放那条路径以前就是漏的。
    /// </summary>
    public Action? BeforeSwap { get; set; }

    /// <summary>
    /// 挂上新源，再停掉并释放旧的。
    /// 先换引用后释放：读者要么拿到新源，要么拿到“还没被释放”的旧源，
    /// 不会在两次读之间撞上已经 Dispose 的对象。
    /// </summary>
    /// <summary>
    /// 挂上新源，再停掉并释放旧的。
    /// 先换引用后释放：读者要么拿到新源，要么拿到“还没被释放”的旧源，
    /// 不会在两次读之间撞上已经 Dispose 的对象。
    /// </summary>
    public void Swap(IFrameSource next)
    {
        ArgumentNullException.ThrowIfNull(next);

        // 在拿锁之前调：钩子会 Join 观察线程（最长 2s），占着锁会把所有读者一起卡住。
        BeforeSwap?.Invoke();

        IFrameSource previous;
        lock (_gate)
        {
            previous = _frames;
            if (ReferenceEquals(previous, next)) return;
            _frames = next;
            Interlocked.Increment(ref _generation);
        }

        // 旧源停机/释放失败不能影响新源：这里只把异常吞掉，采集是否正常由新源自己上报。
        try { previous.Stop(); } catch { /* 旧源已停 */ }
        try { previous.Dispose(); } catch { /* 旧源已放 */ }
    }

    /// <summary>
    /// 停采集并换成一个可查询的空实现（BitBlt 未启动状态）。
    /// 不能留下 null：QueryState / CapturePreview / 诊断导出随时可能来问它。
    /// </summary>
    public void Teardown() => Swap(new BitBltFrameSource());
}
