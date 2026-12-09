namespace XingYuan.Core.Frames;

public enum PixelFormat
{
    /// <summary>BGRA，WGC/DWM 原生格式，每像素 4 字节。</summary>
    Bgra32 = 0,
    /// <summary>BGR，GDI/Shader 打包后的格式，每像素 3 字节，回读与识别都更省。</summary>
    Bgr24 = 1,
    /// <summary>灰度，定位/亮度类小图用。</summary>
    Gray8 = 2,
}

/// <summary>
/// 一帧的元信息。<see cref="TimestampTicks"/> 统一为 <see cref="Diagnostics.Clock.NowTicks"/> 的刻度（Stopwatch），
/// 不允许再混用 TickCount64 / DateTime，否则帧龄会算错。
/// </summary>
public readonly record struct FrameMeta(
    int Sequence,
    long TimestampTicks,
    RectI ClientRect,
    int Width,
    int Height,
    int Stride,
    PixelFormat Format)
{
    public int BytesPerPixel => Format switch
    {
        PixelFormat.Bgra32 => 4,
        PixelFormat.Bgr24 => 3,
        _ => 1,
    };

    public int RequiredBytes => Stride * Height;

    /// <summary>帧龄判断，必须传 <see cref="Diagnostics.Clock.NowTicks"/> 的当前值。</summary>
    public bool IsFresh(long nowTicks, double maxAgeMs = 300)
        => TimestampTicks != 0 && Diagnostics.Clock.TicksToMs(nowTicks - TimestampTicks) <= maxAgeMs;
}

/// <summary>
/// 可复用的帧缓冲。引用计数归零时才回到池里，消费方必须在处理完之前持有租约。
/// </summary>
public sealed class FrameBuffer
{
    private readonly object _gate = new();
    private int _refCount;
    private bool _inUse;

    internal FrameBuffer(int capacity)
    {
        Pixels = new byte[capacity];
    }

    public byte[] Pixels { get; private set; }

    public FrameMeta Meta { get; internal set; }

    public int RefCount
    {
        get { lock (_gate) return _refCount; }
    }

    public ReadOnlySpan<byte> Span => Pixels.AsSpan(0, Meta.RequiredBytes);

    internal bool TryPin()
    {
        lock (_gate)
        {
            if (_refCount == 0 && !_inUse) return false;
            _refCount++;
            return true;
        }
    }

    internal bool TryAcquireForWrite(int requiredBytes)
    {
        lock (_gate)
        {
            if (_refCount != 0) return false;
            _inUse = true;
            if (Pixels.Length < requiredBytes)
            {
                Pixels = new byte[requiredBytes];
            }

            return true;
        }
    }

    internal void ReleaseWriter()
    {
        lock (_gate)
        {
            _inUse = false;
        }
    }

    internal int Release()
    {
        lock (_gate)
        {
            if (_refCount > 0) _refCount--;
            return _refCount;
        }
    }

    /// <summary>池自己持有的引用，保证“最新帧”在无人租借时也不会被回收。</summary>
    internal void AddPoolReference()
    {
        lock (_gate)
        {
            _refCount++;
        }
    }
}

/// <summary>
/// 帧租约。Dispose 即释放引用，不拷贝像素。
/// </summary>
public readonly struct FrameLease : IDisposable
{
    private readonly FrameBuffer _buffer;

    internal FrameLease(FrameBuffer buffer)
    {
        _buffer = buffer;
    }

    public FrameBuffer Buffer => _buffer;

    public FrameMeta Meta => _buffer.Meta;

    public ReadOnlySpan<byte> Span => _buffer.Span;

    public void Dispose() => _buffer.Release();
}

/// <summary>
/// 3 槽环形帧池：采集线程写一槽，消费方读最新槽，过期帧直接丢，不做队列堆积。
/// 这是“到达即取”模型的内存侧实现，避免 1080p 30fps 下每秒 250MB 的无谓拷贝。
/// </summary>
public sealed class FramePool : IDisposable
{
    private readonly FrameBuffer[] _slots;
    private readonly object _gate = new();
    private FrameBuffer? _latest;
    private int _sequence;
    private long _droppedFrames;
    private long _confirmTicks;

    public FramePool(int slotCount = 3)
    {
        if (slotCount < 2) throw new ArgumentOutOfRangeException(nameof(slotCount));
        _slots = new FrameBuffer[slotCount];
        for (var i = 0; i < slotCount; i++)
        {
            _slots[i] = new FrameBuffer(0);
        }
    }

    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);

    /// <summary>
    /// 距上次「确认手里这帧仍代表当前画面」的毫秒数。发布即确认；WGC 在画面静止时由采集线程
    /// 周期打点（见 <see cref="ConfirmLatest"/>）。它和帧的内容时间戳是两件事：内容可以一直不变，
    /// 但“我现在看到的就是此刻的画面”要持续确认，任务才敢在静止画面上读帧、点帧。
    /// </summary>
    public double ConfirmAgeMs => Diagnostics.Clock.AgeMs(Interlocked.Read(ref _confirmTicks));

    /// <summary>
    /// 打一次“确认”：不发布新帧、不推进序列号、不改内容时间戳，只推进确认时刻。
    /// 只允许采集线程在确有把握时调用（会话健康、画面没变），否则会把“采集卡死”伪装成“画面静止”。
    /// </summary>
    public void ConfirmLatest() => Interlocked.Exchange(ref _confirmTicks, Diagnostics.Clock.NowTicks());

    /// <summary>取一槽可写的缓冲；池里全都还被引用时返回 null（调用方应丢帧而不是等待）。</summary>
    public FrameBuffer? Rent(int requiredBytes)
    {
        foreach (var slot in _slots)
        {
            if (slot.TryAcquireForWrite(requiredBytes)) return slot;
        }

        Interlocked.Increment(ref _droppedFrames);
        return null;
    }

    /// <summary>写完后发布为最新帧；上一个最新帧的引用由这里释放。</summary>
    public void Publish(FrameBuffer buffer, FrameMeta meta)
    {
        buffer.Meta = meta with { Sequence = Interlocked.Increment(ref _sequence) };
        // 发布即确认：这帧就是此刻的画面。确认时刻单独记账，绝不改 Meta.TimestampTicks——
        // “点击后必须看到点击之后采到的帧”与录制去重全靠内容时间戳。
        var stamp = buffer.Meta.TimestampTicks;
        Interlocked.Exchange(ref _confirmTicks, stamp == 0 ? Diagnostics.Clock.NowTicks() : stamp);
        // 先取池引用再放开写入位：否则存在“已发布但仍可被 Rent 复用”的窗口，
        // 采集线程会在消费方读取的同时覆盖这块内存。
        buffer.AddPoolReference();
        buffer.ReleaseWriter();

        FrameBuffer? previous;
        lock (_gate)
        {
            previous = _latest;
            _latest = buffer;
        }

        if (previous is not null && previous != buffer)
        {
            previous.Release();
        }
    }

    /// <summary>取消本次写入（采集失败时用）。</summary>
    public void Abandon(FrameBuffer buffer) => buffer.ReleaseWriter();

    /// <summary>取最新帧租约；没有帧或已被别处释放时返回 false。</summary>
    public bool TryGetLatest(out FrameLease lease)
    {
        FrameBuffer? latest;
        lock (_gate) latest = _latest;

        if (latest is null || !latest.TryPin())
        {
            lease = default;
            return false;
        }

        lease = new FrameLease(latest);
        return true;
    }

    public void Dispose()
    {
        FrameBuffer? latest;
        lock (_gate)
        {
            latest = _latest;
            _latest = null;
        }

        latest?.Release();
    }
}
