using XingYuan.Core.Gacha;
using XingYuan.Core.Hosting;
using XingYuan.Core.Logging;
using XingYuan.Core.Storage;

namespace XingYuan.Worker;

/// <summary>
/// Worker 侧的历史库门面（3-4「2B Worker 历史库」）：打开哪个作用域的库、建表、生命周期收在这里，
/// 提交/撤销/统计/查询全部委托给 Core 的 <see cref="HistoryLedger"/>。
///
/// <para>
/// 为什么不把 SQL 写在这个文件里：冒烟工程只引用 Core，把逻辑放在 Core 才能让
/// <c>tests/XingYuan.Tests.Smoke</c> 断言的就是发布出去的那一份代码（不必把 Worker 源文件
/// 链接进测试工程）。本类只做三件事——按作用域开库、建表、给出具名拒绝原因。
/// </para>
///
/// <para>
/// 打开一律走 <see cref="BusinessStore.Open(AccountScope, string, AgentLog?, BusinessStoreMode)"/>：
/// 打不开就留 <see cref="Refusal"/>，绝不「新建一个空库」把用户的库盖掉。
/// </para>
/// </summary>
public sealed class HistoryStore : IDisposable
{
    private readonly AgentLog _log;
    private readonly BusinessStore? _store;
    private readonly HistoryLedger? _ledger;

    public HistoryStore(AccountScope scope, AgentLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        _log = log;
        Scope = scope;

        var opened = BusinessStore.Open(scope, BusinessStoreKinds.History, log);
        Degraded = opened.Degraded;
        if (opened.Store is not { } store)
        {
            Refusal = opened.Refusal ?? "business-store-unavailable";
            _log.Warn($"history store: 打开被拒（{Refusal}），本次会话不提供历史能力");
            return;
        }

        try
        {
            if (HistoryLedger.EnsureSchema(store))
            {
                _log.Info($"history store: 已建 {HistorySchema.BatchesTable} / {HistorySchema.RecordsTable}（schema v{HistorySchema.Version}）");
            }
        }
        catch (BusinessStoreException ex)
        {
            Refusal = ex.Reason;
            store.Dispose();
            _log.Warn($"history store: 建表失败（{ex.Reason}），本次会话不提供历史能力");
            return;
        }

        _store = store;
        _ledger = new HistoryLedger(store, log);
        ReadOnly = opened.ReadOnly || store.ReadOnly;
        NeedsMigration = store.NeedsMigration;
        if (ReadOnly) _log.Warn($"history store: 只读可用（{opened.Degraded ?? "readonly"}），写入会被拒");
    }

    /// <summary>作用域（档案 + 服区）。</summary>
    public AccountScope Scope { get; }

    /// <summary>打不开的具名原因（<c>business-*</c>）；正常为 <c>null</c>。</summary>
    public string? Refusal { get; }

    /// <summary>库是否可用（打不开时为 <c>false</c>，后续调用全部返回具名原因）。</summary>
    public bool Available => _ledger is not null;

    /// <summary>本进程不允许写（冻结标记 / 更高版本的库 / 需要迁移）。</summary>
    public bool ReadOnly { get; }

    /// <summary>需要迁移才能写。</summary>
    public bool NeedsMigration { get; }

    /// <summary>降级原因（正常为空）。</summary>
    public string? Degraded { get; }

    /// <summary>库文件路径（诊断包要带上它）。</summary>
    public string? DatabasePath => _store?.DatabasePath;

    /// <summary>提交一整批（单事务）。同批次同摘要幂等命中，异摘要拒绝。</summary>
    public HistoryCommitOutcome Commit(
        string batchId,
        IReadOnlyList<GachaRecord> records,
        string sourceNamespace,
        string digest,
        DateTimeOffset? importedAt = null)
        => _ledger?.Commit(batchId, records, sourceNamespace, digest, importedAt)
           ?? HistoryCommitOutcome.Reject(Unavailable);

    /// <summary>暂存层核对完后调用。</summary>
    public HistoryCommitOutcome Commit(HistoryStagedBatch batch, DateTimeOffset? importedAt = null)
        => _ledger?.Commit(batch, importedAt) ?? HistoryCommitOutcome.Reject(Unavailable);

    /// <summary>撤销一批（只标记，不删行）。</summary>
    public bool Revoke(string batchId, out string? reason)
    {
        if (_ledger is null)
        {
            reason = Unavailable;
            return false;
        }

        return _ledger.Revoke(batchId, out reason);
    }

    /// <summary>统计汇总；库不可用时返回 <c>null</c>（原因看 <see cref="Refusal"/>）。</summary>
    public HistorySummary? Summarize(HistoryFilter? filter = null) => _ledger?.Summarize(filter);

    /// <summary>分页查询；库不可用时返回 <c>null</c>。</summary>
    public HistoryPage? Query(int offset, int limit, HistoryFilter? filter = null) => _ledger?.Query(offset, limit, filter);

    /// <summary>最近导入的批次（撤销入口用）；库不可用时返回空列表，不抛。</summary>
    public IReadOnlyList<HistoryBatchRow> Batches(int limit = 50)
        => _ledger?.Batches(limit) ?? Array.Empty<HistoryBatchRow>();

    public void Dispose() => _store?.Dispose();

    private string Unavailable => Refusal ?? "business-store-unavailable";
}
