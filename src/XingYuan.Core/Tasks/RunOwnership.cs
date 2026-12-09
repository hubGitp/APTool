namespace XingYuan.Core.Tasks;

/// <summary>
/// 「这一次运行/停止由谁收尾」的唯一凭据（代次号）。
///
/// 解决的是一类收尾竞态：命令异步化之后，<c>Stop</c> 在读循环里立刻回包并把状态置 idle，
/// 而在途的长命令（回放）要过一会儿才走到自己的 <c>finally</c>；如果那个 finally 无条件写状态，
/// 就会把「Stop 之后马上开的那个新任务」的 running 覆盖成 idle——
/// 界面自相矛盾，而且 idle 又能过 <c>idle→starting</c>，第二个任务会把正在跑的采集源拆掉。
///
/// 语义：
/// - <see cref="Begin"/> 由「发起一次运行」或「一次停止接管」调用，返回此后的代次；
/// - <see cref="TryEnd"/> 只在代次没被别人推进过时才提交收尾（提交一次，绝不重复）；
/// - <see cref="Invalidate"/> 用于 Stop / F10：让所有在途收尾一律作废。
///
/// 故意放在 Core：纯状态机、无 IO、无线程，150 条断言能直接覆盖它。
/// 命名与 <c>PauseToken</c> 同风格，宿主只依赖这一个入口。
/// </summary>
public sealed class RunOwnership
{
    // 收尾是冷路径（一次运行一次、一次停止一次），用锁换“检查+提交”原子，比无锁更不容易写错。
    private readonly object _gate = new();
    private long _epoch;

    /// <summary>开一代新的所有权，返回这一代的代次号（调用方自己记住，收尾时交回来）。</summary>
    public long Begin()
    {
        lock (_gate) return ++_epoch;
    }

    /// <summary>最新代次。排障用（诊断包/日志里能看到“现在是第几代”）。</summary>
    public long Current
    {
        get { lock (_gate) return _epoch; }
    }

    /// <summary>
    /// 仍持有这一代时提交收尾。返回 <c>false</c> 表示期间已有更新的运行或一次停止接管了状态，
    /// 调用方必须**放弃**写状态（这正是本类存在的理由）。
    /// </summary>
    public bool TryEnd(long epoch, Action commit)
    {
        ArgumentNullException.ThrowIfNull(commit);
        lock (_gate)
        {
            if (epoch != _epoch) return false;
            commit();
            return true;
        }
    }

    /// <summary>作废所有在途收尾（Stop / F10 / 关机），返回作废后的代次。不改变当前状态字本身。</summary>
    public long Invalidate()
    {
        // 返回新代次而不是让调用方再读 Current：读 Current 会取到别人随后 Begin 代次，
        // F10 就会拿自己的 TryEnd 去提交别人的运行（把 running 覆盖成 idle）。
        lock (_gate) return ++_epoch;
    }
}
