namespace XingYuan.Core.Hosting;

/// <summary>切换事务的状态。只有 <see cref="Idle"/> 允许向游戏发输入。</summary>
public enum AccountSessionState
{
    /// <summary>稳定态：当前档案的 Worker 在跑，输入通道可用。</summary>
    Idle,

    /// <summary>已下达「停任务」，等 Worker 回 Stop 确认。此时输入通道已关闭。</summary>
    AwaitingStop,

    /// <summary>已确认停稳，正在拆旧会话 / 开新档案。</summary>
    Switching,

    /// <summary>切换失败。**不回退到旧档案发键**：等服务恢复或人工重试。</summary>
    Failed,
}

/// <summary>
/// 会话快照（不可变）。切换事务的每一步都产出新快照，界面只读它。
/// <para>
/// <see cref="Active"/> 是「真正连着的那份数据」：切换失败时它仍是旧值——这是
/// 「绝不同时拉起两套输入后端」的落点，不能让目标档案在失败后悄悄变成当前档案。
/// </para>
/// </summary>
public sealed record AccountSessionSnapshot(
    AccountScope Active,
    AccountScope? Target,
    long Generation,
    AccountSessionState State,
    string? Reason)
{
    /// <summary>能不能向游戏发输入：唯一判据，别处不要再各自判断状态。</summary>
    public bool CanSendInput => State == AccountSessionState.Idle;

    /// <summary>切换是否在进行中（含等 Stop 确认）。</summary>
    public bool IsSwitching => State is AccountSessionState.AwaitingStop or AccountSessionState.Switching;

    /// <summary>当前档案 ID。</summary>
    public string AccountId => Active.AccountId;

    /// <summary>当前服区 ID。</summary>
    public string RegionId => Active.RegionId;
}

/// <summary>切换事务的时间预算。写死在上层会各写一份，放这里测试与界面读同一组数。</summary>
public static class AccountSwitchLimits
{
    /// <summary>等 Worker 回 Stop 确认的超时（毫秒）。超时即判「未切换」。</summary>
    public const int StopTimeoutMs = 8000;

    /// <summary>拆旧会话 + 开新档案的总超时（毫秒）。</summary>
    public const int SwitchTimeoutMs = 15000;
}

/// <summary>
/// 切换事务的纯状态机（3-6 的并发地基）。
/// <para>
/// 为什么先把代次做成可测的纯逻辑：切换竞态最容易在 Worker 与 App 两处各写一遍，
/// 变成「看起来都停干净了」。这里只有四个状态、一个单调递增的代次，
/// 所有迟到回包按代次丢弃，失败路径的 <see cref="AccountSessionSnapshot.Active"/> 恒定不动。
/// </para>
/// <para>线程安全：全部走 <c>_gate</c>，快照不可变，读到的永远是一致的一份。</para>
/// </summary>
public sealed class AccountSession
{
    private readonly object _gate = new();
    private long _generation;
    private AccountSessionSnapshot _current;

    /// <summary>以一个已生效的作用域开新会话（代次从 0 起）。</summary>
    public AccountSession(AccountScope active, long generation = 0)
    {
        if (generation < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(generation), generation, "代次不能为负");
        }

        _generation = generation;
        _current = new AccountSessionSnapshot(active, null, generation, AccountSessionState.Idle, null);
    }

    /// <summary>当前快照。</summary>
    public AccountSessionSnapshot Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    /// <summary>下一个代次（只读预览，不推进计数器）。</summary>
    public long NextGeneration
    {
        get
        {
            lock (_gate)
            {
                return _generation + 1;
            }
        }
    }

    /// <summary>能不能发输入（<see cref="AccountSessionSnapshot.CanSendInput"/> 的快捷方式）。</summary>
    public bool CanSendInput => Current.CanSendInput;

    /// <summary>
    /// 开始切换：推进代次 → <see cref="AccountSessionState.AwaitingStop"/>，目标记在快照里。
    /// <para>失败原因：<c>account-switch-busy</c>（已有事务在跑）、<c>account-switch-redundant</c>（目标与当前同一份数据）。</para>
    /// </summary>
    public bool TryBeginSwitch(AccountScope target, out AccountSessionSnapshot snapshot, out string? reason)
    {
        lock (_gate)
        {
            if (_current.State != AccountSessionState.Idle)
            {
                snapshot = _current;
                reason = "account-switch-busy";
                return false;
            }

            if (AccountPaths.IsSameScope(_current.Active, target))
            {
                snapshot = _current;
                reason = "account-switch-redundant";
                return false;
            }

            _generation++;
            _current = _current with
            {
                Target = target,
                Generation = _generation,
                State = AccountSessionState.AwaitingStop,
                Reason = null,
            };
            snapshot = _current;
            reason = null;
            return true;
        }
    }

    /// <summary>
    /// Worker 回 Stop 确认：<see cref="AccountSessionState.AwaitingStop"/> → <see cref="AccountSessionState.Switching"/>。
    /// 迟到/陌生代次一律拒绝（原因 <c>account-generation-stale:&lt;n&gt;</c>）。
    /// </summary>
    public bool TryMarkStopped(long generation, out AccountSessionSnapshot snapshot, out string? reason)
    {
        lock (_gate)
        {
            if (!CheckGeneration(generation, AccountSessionState.AwaitingStop, out snapshot, out reason))
            {
                return false;
            }

            _current = _current with { State = AccountSessionState.Switching };
            snapshot = _current;
            return true;
        }
    }

    /// <summary>
    /// 新档案已起来：<see cref="AccountSessionState.Switching"/> → <see cref="AccountSessionState.Idle"/>，
    /// <see cref="AccountSessionSnapshot.Active"/> 换成目标。只有这一步会让当前作用域变化。
    /// </summary>
    public bool TryCompleteSwitch(long generation, out AccountSessionSnapshot snapshot, out string? reason)
    {
        lock (_gate)
        {
            if (!CheckGeneration(generation, AccountSessionState.Switching, out snapshot, out reason))
            {
                return false;
            }

            var target = _current.Target;
            if (target is null)
            {
                // 理论上到不了（Switch 态必有目标）；真到了就按失败处理，别把空目标写进 Active。
                _current = _current with { State = AccountSessionState.Failed, Reason = "account-switch-target-missing" };
                snapshot = _current;
                reason = "account-switch-target-missing";
                return false;
            }

            _current = _current with
            {
                Active = target.Value,
                Target = null,
                State = AccountSessionState.Idle,
                Reason = null,
            };
            snapshot = _current;
            reason = null;
            return true;
        }
    }

    /// <summary>
    /// 切换失败：进入 <see cref="AccountSessionState.Failed"/>，<see cref="AccountSessionSnapshot.Active"/> **保持旧值**。
    /// 迟到代次的失败也要能上报（服务已经乱了），所以这里不校验状态，只校验代次是否过期。
    /// </summary>
    public bool Fail(long generation, string failReason, out AccountSessionSnapshot snapshot, out string? reason)
    {
        lock (_gate)
        {
            if (generation != _generation)
            {
                snapshot = _current;
                reason = $"account-generation-stale:{generation}";
                return false;
            }

            if (_current.State == AccountSessionState.Failed)
            {
                snapshot = _current;
                reason = "account-switch-already-failed";
                return false;
            }

            _current = _current with { State = AccountSessionState.Failed, Reason = failReason };
            snapshot = _current;
            reason = null;
            return true;
        }
    }

    /// <summary>
    /// 从失败里恢复：回到 <see cref="AccountSessionState.Idle"/>、<see cref="AccountSessionSnapshot.Active"/> 仍指旧作用域，
    /// 代次再 +1（这样失败前发出的回包全部作废）。
    /// </summary>
    public AccountSessionSnapshot Recover(string? reason = null)
    {
        lock (_gate)
        {
            _generation++;
            _current = _current with
            {
                Target = null,
                Generation = _generation,
                State = AccountSessionState.Idle,
                Reason = reason,
            };
            return _current;
        }
    }

    /// <summary>迟到的回包该不该采信：代次相等，且会话没进失败态。</summary>
    public bool AcceptsReply(long generation)
        => Current is { State: not AccountSessionState.Failed } snapshot && snapshot.Generation == generation;

    /// <summary>该代次是不是过期了（界面给「已过期的结果」打标用）。</summary>
    public bool IsStale(long generation)
    {
        lock (_gate)
        {
            return generation != _generation;
        }
    }

    /// <summary>代次与状态的双重校验，失败时给出具名原因。</summary>
    private bool CheckGeneration(
        long generation, AccountSessionState expected, out AccountSessionSnapshot snapshot, out string? reason)
    {
        if (generation != _generation)
        {
            snapshot = _current;
            reason = $"account-generation-stale:{generation}";
            return false;
        }

        if (_current.State != expected)
        {
            snapshot = _current;
            reason = $"account-switch-state:{_current.State}";
            return false;
        }

        snapshot = _current;
        reason = null;
        return true;
    }
}
