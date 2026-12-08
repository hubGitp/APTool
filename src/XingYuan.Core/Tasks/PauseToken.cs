namespace XingYuan.Core.Tasks;

/// <summary>
/// 任务级暂停闸门。Pause 时任务在**节点边界**停住（不打断正在执行的单个动作，
/// 因为半截动作被打断等于输入状态未知），Resume 后从同一个节点继续。
/// 采集侧的暂停由 <see cref="Capture.IFrameSource.SetPaused"/> 单独负责：
/// 两者一起做，才是“画面停了、操作也停了”。
/// </summary>
public sealed class PauseToken
{
    private readonly object _gate = new();
    private TaskCompletionSource<bool> _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsPaused { get; private set; }

    public void Pause()
    {
        lock (_gate)
        {
            if (IsPaused) return;
            IsPaused = true;
            _resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void Resume()
    {
        TaskCompletionSource<bool>? pending;
        lock (_gate)
        {
            if (!IsPaused) return;
            IsPaused = false;
            pending = _resume;
        }

        pending.TrySetResult(true);
    }

    /// <summary>节点执行前调用：暂停中就挂起，直到 Resume 或取消（取消会抛 OperationCanceledException）。</summary>
    public async Task WaitIfPausedAsync(CancellationToken ct)
    {
        Task task;
        lock (_gate)
        {
            if (!IsPaused) return;
            task = _resume.Task;
        }

        // 不要在这里 TrySetCanceled：那会把闸门永久置为已取消，Resume 后再用就永远抛异常。
        // 交给 WaitAsync(ct) 处理取消，闸门本身保持可复用。
        await task.WaitAsync(ct).ConfigureAwait(false);
    }
}
