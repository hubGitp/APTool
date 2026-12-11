using System.ComponentModel;
using System.Diagnostics;
using XingYuan.Core.Hosting;
using XingYuan.Core.Logging;
using XingYuan.Worker.Native;

namespace XingYuan.Worker;

/// <summary>
/// 目标窗口绑定：记住「句柄 + 进程号 + 进程创建时间」三元组。
/// <para>
/// 只记句柄是不够的：游戏重启后系统会把同一个句柄号发给新窗口（甚至是别的程序），
/// 那时“句柄还在”不代表“还是那个游戏”，输入就会打到别人身上。
/// 进程创建时间把这种复用挡在外面——三者任一变化即视为换了窗口。
/// </para>
/// </summary>
internal sealed class WindowBinding(AgentLog log)
{
    private BoundWindow? _bound;

    /// <summary>当前绑定；没绑过或已解绑时为 <c>null</c>。</summary>
    public BoundWindow? Bound => _bound;

    /// <summary>
    /// 绑定句柄。成功返回 true 且 <paramref name="reason"/> 为 <c>null</c>；
    /// 失败返回 false 并给出具名原因（<c>window-missing</c> / <c>window-process-unavailable</c>）。
    /// </summary>
    public bool TryBind(nint handle, out string? reason)
    {
        var sampled = Sample(handle, out reason);
        if (sampled is null)
        {
            log.Warn($"窗口绑定失败：{reason} handle=0x{handle:X}");
            return false;
        }

        _bound = sampled;
        reason = null;
        return true;
    }

    /// <summary>
    /// 复核当前句柄是否还是绑过一次的那个窗口。<c>null</c> 表示没变；
    /// 否则先解绑再返回具名原因（<c>window-unbound</c> / <c>window-gone</c> / <c>window-identity-changed</c>）。
    /// </summary>
    public string? Check(nint currentHandle)
    {
        var bound = _bound;
        if (bound is null) return "window-unbound";

        if (currentHandle == 0 || !Win32.IsWindow(currentHandle))
        {
            Release();
            log.Warn($"窗口已消失（handle=0x{currentHandle:X}），解绑 {bound}");
            return "window-gone";
        }

        // 句柄复用：号还是那个号，背后的进程已经换了。采样失败也走这条（身份不可信即视为变了）。
        var sampled = Sample(currentHandle, out _);
        if (sampled is null || !bound.SameAs(sampled))
        {
            Release();
            log.Warn($"窗口身份已变，解绑 {bound}");
            return "window-identity-changed";
        }

        return null;
    }

    /// <summary>解绑（换窗口前、关机、窗口消失后都走这里）。</summary>
    public void Release() => _bound = null;

    /// <summary>采样窗口身份。失败返回 <c>null</c> 并给出具名原因，绝不返回一个「猜的」身份。</summary>
    private static BoundWindow? Sample(nint handle, out string? reason)
    {
        if (handle == 0)
        {
            reason = "window-missing";
            return null;
        }

        // 返回的是该窗口所属线程的 ID，这里只借它的 out 参数取进程号（与 GameWindowFinder 一致）。
        _ = Win32.GetWindowThreadProcessId(handle, out var pid);
        long startTicks = 0;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            startTicks = process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or Win32Exception)
        {
            // 无权读创建时间（受保护进程等）：退化成「句柄 + 进程号」绑定。
            // 宁可少挡一次句柄复用，也不要让正常启动因为读不到进程时间被拒；
            // 进程真死了的情况由 Check() 里的 IsWindow 先挡。
            startTicks = 0;
        }

        reason = null;
        return new BoundWindow(handle, (int)pid, startTicks, GameWindowFinder.Title(handle));
    }
}
