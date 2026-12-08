using System.Runtime.CompilerServices;
using System.Threading.Channels;
namespace XingYuan.Core.Framework;

// A single ordered, bounded queue. Critical messages may evict telemetry, never each other.
public sealed class BoundedMessageQueue<T>(int capacity, Func<T, WireMessage> message)
{
    private readonly object sync = new();
    private readonly LinkedList<T> items = new();
    private readonly Channel<bool> wake = Channel.CreateBounded<bool>(1);
    private bool completed;
    private long dropped;
    public long DroppedCount { get { lock(sync) return dropped; } }
    private bool Discardable(T value) => message(value) is { Kind: MessageKind.Event, Method: "task.progress" or "task.log" };
    public bool TryWrite(T value)
    {
        lock(sync)
        {
            if(completed) return false;
            if(items.Count >= capacity)
            {
                if(Discardable(value)) { dropped++; return true; }
                var victim=items.First;
                while(victim!=null && !Discardable(victim.Value)) victim=victim.Next;
                if(victim==null) return false;
                items.Remove(victim); dropped++;
            }
            items.AddLast(value); wake.Writer.TryWrite(true); return true;
        }
    }
    public void Complete() { lock(sync) { completed=true; wake.Writer.TryComplete(); } }
    public async IAsyncEnumerable<T> ReadAllAsync([EnumeratorCancellation] CancellationToken ct=default)
    {
        while(await wake.Reader.WaitToReadAsync(ct))
        {
            wake.Reader.TryRead(out _);
            while(true)
            {
                ct.ThrowIfCancellationRequested();
                T value;
                lock(sync) { if(items.First==null) break; value=items.First.Value; items.RemoveFirst(); }
                yield return value;
            }
        }
    }
}
