namespace XingYuan.Core.Diagnostics;

public enum WatchdogVerdict
{
    /// <summary>还在等，什么都不做。</summary>
    Healthy = 0,
    /// <summary>心跳停了但还不能判死：发一条探活（QueryState），别杀进程。</summary>
    Probe = 1,
    /// <summary>探活也没回：确认失联，按退避决定重启或放弃。</summary>
    ConfirmLost = 2,
    /// <summary>窗口内重启次数超限，停止自动恢复（防止“每几秒杀一次”的重启风暴）。</summary>
    Backoff = 3,
}

/// <summary>
/// 两段式 Worker 看门狗（纯状态机，不碰 UI 与进程，便于单测）。
/// 判定链：心跳年龄 ≥ suspectAfter → 探活 → 探活超时 → 确认失联。
/// 单点阈值（一到点就杀）会把 GC 抖动、大消息占管道误判成死亡，一次误杀等于任务从头再来。
/// </summary>
public sealed class WorkerWatchdog
{
    private readonly double _suspectAfterSeconds;
    private readonly double _probeTimeoutSeconds;
    private readonly int _maxRestarts;
    private readonly double _windowSeconds;
    private readonly Queue<double> _restarts = new();

    private double? _suspectAtSeconds;

    public WorkerWatchdog(
        double suspectAfterSeconds = 2.0,
        double probeTimeoutSeconds = 0.5,
        int maxRestarts = 3,
        double windowSeconds = 300)
    {
        _suspectAfterSeconds = suspectAfterSeconds;
        _probeTimeoutSeconds = probeTimeoutSeconds;
        _maxRestarts = maxRestarts;
        _windowSeconds = windowSeconds;
    }

    public bool IsSuspect => _suspectAtSeconds is not null;

    /// <summary>每次定时器 tick 调一次。nowSeconds 用单调时钟（秒）。</summary>
    public WatchdogVerdict Observe(double heartbeatAgeSeconds, double nowSeconds)
    {
        if (heartbeatAgeSeconds < _suspectAfterSeconds) return WatchdogVerdict.Healthy;

        if (_suspectAtSeconds is null)
        {
            _suspectAtSeconds = nowSeconds;
            return WatchdogVerdict.Probe;
        }

        if (nowSeconds - _suspectAtSeconds < _probeTimeoutSeconds) return WatchdogVerdict.Healthy;

        _suspectAtSeconds = null;
        Prune(nowSeconds);
        return _restarts.Count >= _maxRestarts ? WatchdogVerdict.Backoff : WatchdogVerdict.ConfirmLost;
    }

    /// <summary>心跳或探活回包到达：撤销疑似状态。</summary>
    public void OnHeartbeat() => _suspectAtSeconds = null;

    /// <summary>重启成功后记账，用于窗口内退避。</summary>
    public void OnRestarted(double nowSeconds)
    {
        Prune(nowSeconds);
        _restarts.Enqueue(nowSeconds);
    }

    public int RestartsInWindow(double nowSeconds)
    {
        Prune(nowSeconds);
        return _restarts.Count;
    }

    private void Prune(double nowSeconds)
    {
        while (_restarts.Count > 0 && nowSeconds - _restarts.Peek() > _windowSeconds) _restarts.Dequeue();
    }
}


