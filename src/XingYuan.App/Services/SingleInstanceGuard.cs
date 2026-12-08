using System.Threading;

namespace XingYuan.App.Services;

/// <summary>
/// 单实例守卫：用命名 Mutex 保证同一台机器上只会有一个 App 实例，
/// 避免两个实例各拉起一个 Worker、争抢同一个管道与端口。
/// 第二个实例只拿到 <see cref="IsPrimary"/> = false，不会创建任何子进程。
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    public const string DefaultMutexName = @"Local\XingYuan.App.SingleInstance";

    private Mutex? mutex;

    private SingleInstanceGuard(Mutex? owned, bool isPrimary)
    {
        mutex = owned;
        IsPrimary = isPrimary;
    }

    /// <summary>本进程是否是唯一的主实例。</summary>
    public bool IsPrimary { get; }

    public static SingleInstanceGuard Acquire(string name = DefaultMutexName)
    {
        try
        {
            var m = new Mutex(initiallyOwned: true, name, out bool createdNew);
            if (createdNew) return new SingleInstanceGuard(m, true);
            // 已存在：本次没有获得所有权，必须立即释放句柄，否则会一直占着内核对象。
            m.Dispose();
            return new SingleInstanceGuard(null, false);
        }
        catch (UnauthorizedAccessException)
        {
            // 另一个用户会话 / 更高权限的实例持有同名 Mutex：同样视为「已有实例」。
            return new SingleInstanceGuard(null, false);
        }
    }

    public void Dispose()
    {
        var m = Interlocked.Exchange(ref mutex, null);
        if (m == null) return;
        try { m.ReleaseMutex(); } catch { /* 未持有或已放弃，忽略 */ }
        m.Dispose();
    }
}
