namespace XingYuan.Worker.Capture;

/// <summary>
/// 帧缓冲池：复用采集用的 byte[] 缓冲，避免每帧大分配。
/// 消费者通过 <see cref="TryRent"/> 拿到租约，用完 <see cref="Lease.Dispose"/> 归还。
///
/// 关键约束：租约一旦交给消费者，其缓冲在 <see cref="Lease.Dispose"/> 之前绝不回收、绝不分配给别的帧。
/// 消费者的 <see cref="XingYuan.Core.Framework.Frame.Bgra"/> 可能仍引用这块缓冲，
/// 提前回收会造成数据竞争与画面错乱。因此池满时本方法返回 false，
/// 由调用方丢弃本帧（丢帧）而不是覆盖消费者手里的缓冲，也绝不无限分配。
///
/// 缓冲总数严格不超过 maxInFlight：空闲表中尺寸不符的缓冲会被回收后重新分配（不增长总量）。
/// 线程安全；缓冲按精确大小复用（帧几何校验要求 Bgra.Length == Stride*Height）。
/// </summary>
public sealed class FrameBufferPool
{
    private readonly int maxInFlight;
    private readonly object sync = new();
    private readonly List<byte[]> free = new();
    private readonly LinkedList<Lease> inFlight = new();
    private long dropped;

    public FrameBufferPool(int maxInFlight)
    {
        this.maxInFlight = maxInFlight > 0 ? maxInFlight : 4;
    }

    /// <summary>因池满而丢弃的帧数（调用方拿不到缓冲，主动丢帧）。</summary>
    public long DroppedCount { get { lock (sync) return dropped; } }

    /// <summary>当前在途（消费者仍持有）的租约数。</summary>
    public int InFlightCount { get { lock (sync) return inFlight.Count; } }

    /// <summary>缓冲总数（空闲 + 在途），恒不超过 maxInFlight。</summary>
    public int TotalCount { get { lock (sync) return free.Count + inFlight.Count; } }

    /// <summary>
    /// 尝试租借一块长度恰为 <paramref name="size"/> 的缓冲。
    /// 成功返回 true 并给出独占租约；池满（所有缓冲都在消费者手里）时返回 false，
    /// 此时调用方必须丢弃本帧，且 <see cref="DroppedCount"/> 加一。
    /// </summary>
    public bool TryRent(int size, out Lease? lease)
    {
        if (size < 0) throw new ArgumentOutOfRangeException(nameof(size));
        lock (sync)
        {
            // 1. 复用一块恰好等大的空闲缓冲（空闲缓冲没有任何消费者持有，可安全复用）。
            for (int i = 0; i < free.Count; i++)
            {
                if (free[i].Length == size)
                {
                    var buf = free[i];
                    free.RemoveAt(i);
                    lease = Track(new Lease(this, buf));
                    return true;
                }
            }

            // 2. 未到上限：新分配一块。
            if (free.Count + inFlight.Count < maxInFlight)
            {
                lease = Track(new Lease(this, new byte[size]));
                return true;
            }

            // 3. 已到上限但空闲表里有尺寸不符的缓冲：回收一个空闲槽位重新分配。
            //    空闲缓冲没有消费者持有，回收安全；总量不变，不会无限增长。
            if (free.Count > 0)
            {
                free.RemoveAt(free.Count - 1);
                lease = Track(new Lease(this, new byte[size]));
                return true;
            }

            // 4. 全部缓冲都在消费者手里：绝不回收在途租约，返回 false 让调用方丢帧。
            dropped++;
            lease = null;
            return false;
        }
    }

    private Lease Track(Lease lease)
    {
        inFlight.AddLast(lease);
        return lease;
    }

    private void Return(Lease lease)
    {
        lock (sync)
        {
            if (inFlight.Remove(lease))
                free.Add(lease.Buffer);
        }
    }

    public sealed class Lease : IDisposable
    {
        private FrameBufferPool? owner;

        public byte[] Buffer { get; }

        internal Lease(FrameBufferPool owner, byte[] buffer)
        {
            this.owner = owner;
            Buffer = buffer;
        }

        public void Dispose()
        {
            var o = Interlocked.Exchange(ref owner, null);
            o?.Return(this);
        }
    }
}
