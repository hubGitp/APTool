using System.Threading;

namespace XingYuan.Core.Shell;

/// <summary>
/// 单实例「唤回」通道：第一个实例开一个命名事件等着，第二个实例敲一下事件就退出，
/// 第一个实例收到信号把窗口从最小化拉起来放到最前。
///
/// 为什么不再用「弹一个框说已在运行」：用户双击图标的本意是「我要看那个窗口」，
/// 弹框只会让人多点一次。这里只做通知，不传数据——不引入管道，也不改既有 IPC。
/// </summary>
public sealed class AppActivation : IDisposable
{
    /// <summary>事件名前缀；后面接用户名，避免多用户会话互相抢。</summary>
    public const string Prefix = @"Local\XingYuan.App.Activate.";

    private readonly EventWaitHandle _handle;
    private bool _disposed;
    private volatile bool _stopped;

    private AppActivation(EventWaitHandle handle) => _handle = handle;

    /// <summary>某个用户对应的事件名。</summary>
    public static string NameFor(string? user)
    {
        var name = string.IsNullOrWhiteSpace(user) ? Environment.UserName : user.Trim();
        return Prefix + name;
    }

    /// <summary>
    /// 建（或复用）本用户的唤回通道。第一个实例先拿到；第二个实例拿到的是同一个内核事件，
    /// 但第二个实例只用 <see cref="TrySignalExisting"/> 敲一下就走，不会进到这里。
    /// </summary>
    public static AppActivation? TryOpen(string? user, out string reason)
    {
        reason = string.Empty;
        if (!OperatingSystem.IsWindows())
        {
            reason = "唤回通道只在 Windows 上可用";
            return null;
        }
        var name = NameFor(user);
        try
        {
            var handle = new EventWaitHandle(false, EventResetMode.AutoReset, name, out _);
            return new AppActivation(handle);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            reason = $"唤回通道开不了：{ex.Message}";
            return null;
        }
    }

    /// <summary>
    /// 第二个实例用：有别的实例在等，就敲一下并返回 true；没人等就返回 false（自己照常启动）。
    /// </summary>
    public static bool TrySignalExisting(string? user)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        var name = NameFor(user);
        try
        {
            using var handle = EventWaitHandle.OpenExisting(name);
            handle.Set();
            return true;
        }
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>通知已经在等着的那个实例。</summary>
    public void Signal()
    {
        if (_disposed) return;
        try
        {
            _handle.Set();
        }
        catch (ObjectDisposedException)
        {
            // 退出竞态：通道已释放，忽略即可。
        }
    }

    /// <summary>等一次唤回信号；超时返回 false（自动重置，下次还得重新来一遍）。</summary>
    public bool TryWait(TimeSpan timeout)
    {
        // 已经明确停止的通道不再交付信号：Stop() 敲的那一下只是叫醒等待者，不是一次真唤回。
        if (_disposed || _stopped) return false;
        try
        {
            return _handle.WaitOne(timeout);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>
    /// 等一次唤回信号：超时返回 <see cref="ActivationWait.Timeout"/>，调用方接着等；
    /// 已经明确停止（或事件已释放）返回 <see cref="ActivationWait.Stopped"/>。
    /// 两者必须分得开——以前超时也返回 false，首次空闲超过一次等待就把监听线程收掉了，
    /// 之后双击图标再也没反应。
    /// </summary>
    public ActivationWait Wait(int timeoutMilliseconds)
    {
        if (_stopped) return ActivationWait.Stopped;
        try
        {
            return _handle.WaitOne(timeoutMilliseconds) ? ActivationWait.Signaled : ActivationWait.Timeout;
        }
        catch (ObjectDisposedException)
        {
            return ActivationWait.Stopped;
        }
    }

    /// <summary>
    /// 明确停止：先置停止标记、再敲一下事件，等在里面的线程立刻醒来并看到
    /// <see cref="ActivationWait.Stopped"/>，不必等下一次超时。
    /// </summary>
    public void Stop()
    {
        _stopped = true;
        Signal();
    }

    /// <summary>是否已经明确停止。</summary>
    public bool IsStopped => _stopped;

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _handle.Dispose();
    }
}

/// <summary>一次唤回等待的结果：超时与“已经停止”必须分得开。</summary>
public enum ActivationWait
{
    /// <summary>收到了唤回信号。</summary>
    Signaled,

    /// <summary>这次没人敲，调用方继续等。</summary>
    Timeout,

    /// <summary>调用方已要求停止，监听线程该退出了。</summary>
    Stopped,
}
