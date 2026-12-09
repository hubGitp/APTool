namespace XingYuan.Worker;

/// <summary>
/// Worker 的字符串状态机（idle / starting / running / paused / replaying）。
///
/// 取值集合与迁移顺序与拆分前**完全一致**——顺手把它重写成枚举 + 转移表是这轮最大的行为差异来源，不值当。
/// 只是从 WorkerHost 的一个字段搬到一个类：六个职责都要改它，集中一处才看得清“谁在什么时候改了状态”。
/// </summary>
internal sealed class WorkerState
{
    public const string Idle = "idle";
    public const string Starting = "starting";
    public const string Running = "running";
    public const string Paused = "paused";
    public const string Replaying = "replaying";

    private readonly object _gate = new();
    private string _value = Idle;

    public string Value
    {
        get { lock (_gate) return _value; }
    }

    public void Set(string value)
    {
        lock (_gate) _value = value;
    }

    public bool Is(string value)
    {
        lock (_gate) return _value == value;
    }

    public bool IsIdle => Is(Idle);

    /// <summary>
    /// 原子地把状态从 <paramref name="expected"/> 迁到 <paramref name="next"/>。
    /// 返回 false 时通过 <paramref name="current"/> 交出当前状态，调用方据此回 <c>busy:xxx</c>。
    /// </summary>
    public bool TryTransition(string expected, string next, out string current)
    {
        lock (_gate)
        {
            current = _value;
            if (_value != expected) return false;
            _value = next;
            return true;
        }
    }

    /// <summary>任务/回放收尾时回到的状态：暂停闸门还按着就停在 paused，否则回 idle。</summary>
    public static string Settle(bool paused) => paused ? Paused : Idle;
}
