using System.Collections.Concurrent;
using XingYuan.Core.Logging;

namespace XingYuan.Core.Storage;

/// <summary>
/// 业务库的独占门闩（跨进程 + 进程内两层）。
/// <para>
/// 覆盖范围只有「停写 → 迁移/快照 → 切换结束」这一小段，**业务路径不许长期持有**：
/// 占着门闩写业务数据，会让迁移永远抢不到，也会让 App 侧的只读观察一直排队。
/// </para>
/// <para>
/// 实现刻意用「文件句柄独占」而不是「文件是否存在」：进程被强杀时内核自动释放句柄，
/// 不会留下一个谁也解不开的死锁；空的 <c>.latch</c> 文件保留下来是无害的，
/// 它本身不代表被占用（<see cref="File.Exists"/> 判定会把残留文件误判成锁）。
/// </para>
/// </summary>
public sealed class BusinessStoreLatch : IDisposable
{
    /// <summary>门闩文件后缀：<c>&lt;kind&gt;.db.latch</c>。</summary>
    public const string Suffix = ".latch";

    /// <summary>进程内互斥（同一进程两处抢也必须互斥；文件句柄在 Windows 上对同进程也可重入不了，
    /// 但它的错误码不可控，所以叠一把显式的信号量）。</summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> InProcess =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly SemaphoreSlim _processGate;
    private readonly FileStream _handle;
    private bool _disposed;

    private BusinessStoreLatch(string path, SemaphoreSlim processGate, FileStream handle)
    {
        Path = path;
        _processGate = processGate;
        _handle = handle;
    }

    /// <summary>门闩文件路径（<c>&lt;库&gt;.latch</c>）。</summary>
    public string Path { get; }

    public static string PathFor(string databasePath) => databasePath + Suffix;

    /// <summary>
    /// 抢门闩。超时或抢占不到返回 <c>false</c> 并给出具名原因（<c>latch-busy</c> / <c>latch-denied</c>），
    /// 绝不无限等——迁移卡死比迁移失败更糟。
    /// </summary>
    public static bool TryAcquire(
        string databasePath,
        TimeSpan timeout,
        out BusinessStoreLatch? latch,
        out string? reason,
        AgentLog? log = null)
    {
        latch = null;
        reason = null;
        var latchPath = PathFor(databasePath);
        var wait = timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout;
        var gate = InProcess.GetOrAdd(latchPath, static _ => new SemaphoreSlim(1, 1));
        if (!gate.Wait(wait))
        {
            reason = "latch-busy";
            return false;
        }

        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(latchPath)!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            gate.Release();
            log?.Warn($"business store: 门闩目录不可写（{latchPath}）：{ex.Message}");
            reason = "latch-denied";
            return false;
        }

        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            try
            {
                var handle = new FileStream(latchPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                latch = new BusinessStoreLatch(latchPath, gate, handle);
                return true;
            }
            catch (IOException)
            {
                // 被别的进程占着：继续等在窗口内，不把它当失败。
            }
            catch (UnauthorizedAccessException ex)
            {
                gate.Release();
                log?.Warn($"business store: 门闩文件不可写（{latchPath}）：{ex.Message}");
                reason = "latch-denied";
                return false;
            }

            if (DateTime.UtcNow >= deadline)
            {
                gate.Release();
                reason = "latch-busy";
                return false;
            }

            Thread.Sleep(25);
        }
    }

    /// <summary>抢不到就抛 <see cref="BusinessStoreException"/>（原因 <c>latch-busy</c>）。</summary>
    public static BusinessStoreLatch Acquire(string databasePath, TimeSpan timeout, AgentLog? log = null)
    {
        if (TryAcquire(databasePath, timeout, out var latch, out var reason, log) && latch is not null) return latch;
        throw new BusinessStoreException(reason ?? "latch-busy", $"抢不到业务库门闩：{PathFor(databasePath)}");
    }

    /// <summary>释放门闩。**不删文件**：删掉会和「另一进程刚好打开」竞态出两个持锁者。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _handle.Dispose();
        }
        finally
        {
            _processGate.Release();
        }
    }
}
