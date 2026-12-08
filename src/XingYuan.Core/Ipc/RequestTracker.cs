using XingYuan.Core.Diagnostics;

namespace XingYuan.Core.Ipc;

/// <summary>
/// 在途请求表：App 每发一条命令记一个 deadline，收到回包就摘掉。
/// 过期没回包说明 Worker “活着但不应答”（比管道断开更难发现），交给上层判失联。
/// 之前 RequestId 只做回声，App 端发出去等不到回复就无限挂着。
/// </summary>
public sealed class RequestTracker
{
    private readonly object _gate = new();
    private readonly Dictionary<long, PendingRequest> _pending = new();

    public readonly record struct PendingRequest(long Id, string Method, long DeadlineTicks, bool Probed);

    public int Count
    {
        get { lock (_gate) return _pending.Count; }
    }

    public void Track(long id, string method, long nowTicks, TimeSpan timeout)
    {
        lock (_gate)
        {
            _pending[id] = new PendingRequest(id, method, nowTicks + Clock.MsToTicks(timeout.TotalMilliseconds), false);
        }
    }

    /// <summary>收到回包。返回 true 表示确实是本表记录的请求（旧实现里任何 Reply 都会被当成成功日志）。</summary>
    public bool Complete(long id)
    {
        lock (_gate)
        {
            return _pending.Remove(id);
        }
    }

    /// <summary>取出一条过期请求（按 id 顺序，最早的先出），用于逐个报超时。</summary>
    public PendingRequest? TakeExpired(long nowTicks)
    {
        lock (_gate)
        {
            PendingRequest? oldest = null;
            long oldestId = long.MaxValue;
            foreach (var pair in _pending)
            {
                if (nowTicks < pair.Value.DeadlineTicks) continue;
                if (pair.Key >= oldestId) continue;
                oldest = pair.Value;
                oldestId = pair.Key;
            }

            if (oldest is { } expired) _pending.Remove(expired.Id);
            return oldest;
        }
    }

    public void Clear()
    {
        lock (_gate) _pending.Clear();
    }
}
