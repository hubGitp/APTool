using XingYuan.Core.Gacha;
using XingYuan.Core.Hosting;
using XingYuan.Core.Logging;
using XingYuan.Core.Storage;

namespace XingYuan.Worker;

/// <summary>
/// Worker 侧的历史导入 API（3-4「2B 分块暂存提交」的接线面）：一个 <see cref="HistoryApi"/> 对应
/// 一个档案的一个服区，同一个实例同一时刻只允许一个写入会话。
///
/// <para>
/// 三层职责分明：分块暂存与末块核对在 <see cref="HistoryStaging"/>（Core），单事务发布在
/// <see cref="HistoryStore"/> → <see cref="HistoryLedger"/>（Core）。本类只把两者串起来，
/// 并负责在切换档案、断连、Worker 关机时把未提交暂存丢掉。
/// </para>
///
/// <para>
/// 接线注意：命令分发不要自己再判「有没有会话」，一律看返回的具名原因
/// （<c>history-stage-*</c> / <c>history-commit-*</c>）。
/// </para>
/// </summary>
public sealed class HistoryApi : IDisposable
{
    private readonly AgentLog _log;
    private readonly HistoryStore _store;
    private readonly HistoryStaging _staging;
    private bool _disposed;

    /// <param name="scope">档案 + 服区（切档案/换服区＝换一个实例）。</param>
    /// <param name="log">日志。</param>
    /// <param name="stageRoot">暂存根；默认 <c>&lt;档案根&gt;/history/stage</c>。</param>
    /// <param name="retention">暂存保留期；默认 10 分钟。</param>
    /// <param name="clock">时间源（测试注入假时钟，正常留 <c>null</c>）。</param>
    public HistoryApi(
        AccountScope scope,
        AgentLog log,
        string? stageRoot = null,
        TimeSpan? retention = null,
        Func<DateTimeOffset>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        _log = log;
        Scope = scope;
        _store = new HistoryStore(scope, log);
        _staging = new HistoryStaging(scope, stageRoot, retention, clock, log);
    }

    /// <summary>作用域（档案 + 服区）。</summary>
    public AccountScope Scope { get; }

    /// <summary>历史库打不开的具名原因（<c>business-*</c>）；正常为 <c>null</c>。</summary>
    public string? Refusal => _store.Refusal;

    /// <summary>暂存根目录（诊断包要带上它）。</summary>
    public string StageDirectory => _staging.StageDirectory;

    /// <summary>当前打开的批次；没有会话时为 <c>null</c>。</summary>
    public string? OpenBatchId => _staging.OpenBatchId;

    /// <summary>收一块载荷。<paramref name="declaration"/> 首次必须给（令牌绑定档案/服区/代次/条数/摘要）。</summary>
    public HistoryStageResult Stage(string batchId, int chunkIndex, string payload, HistoryStageDeclaration? declaration = null)
        => _staging.Stage(batchId, chunkIndex, payload, declaration);

    /// <summary>
    /// 末块核对 + 单事务发布。<paramref name="batchId"/> 为 <c>null</c> 时提交当前会话的批次。
    /// 暂存无论成败都会清掉（暂存不是存档）。
    /// </summary>
    public HistoryCommitOutcome Commit(string? batchId = null) => _staging.Commit(batch => _store.Commit(batch), batchId);

    /// <summary>丢弃未提交暂存（断连 / 切档案 / 换服区 / 用户取消都走这里）。</summary>
    public int Abort(string? reason = null) => _staging.Abort(reason);

    /// <summary>周期清理过期暂存。</summary>
    public int Cleanup() => _staging.Cleanup();

    /// <summary>
    /// Worker 启动时调用：<paramref name="force"/> 为 <c>true</c> 时把上一个进程留下的暂存一律回收；
    /// 运行期用 <c>false</c> 只回收超过保留期的目录。
    /// </summary>
    public int RecoverOrphans(bool force = false) => _staging.RecoverOrphans(force);

    /// <summary>撤销一批；库不可用时返回 <c>false</c> 并给具名原因。</summary>
    public bool Revoke(string batchId, out string? reason) => _store.Revoke(batchId, out reason);

    /// <summary>统计汇总；库不可用时返回 <c>null</c>（原因看 <see cref="Refusal"/>）。</summary>
    public HistorySummary? Summarize(HistoryFilter? filter = null) => _store.Summarize(filter);

    /// <summary>分页查询；库不可用时返回 <c>null</c>。</summary>
    public HistoryPage? Query(int offset, int limit, HistoryFilter? filter = null) => _store.Query(offset, limit, filter);

    /// <summary>最近导入的批次（撤销入口用）；库不可用时为空列表（原因看 <see cref="Refusal"/>）。</summary>
    public IReadOnlyList<HistoryBatchRow> Batches(int limit = 50) => _store.Batches(limit);

    /// <summary>关机/切档案：先丢暂存再关库，顺序反了会留下无主块文件。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var aborted = _staging.Abort("history-stage-session-closed");
        if (aborted > 0) _log.Info($"history api: 关机前丢弃未提交暂存 {aborted} 份");
        _store.Dispose();
    }
}
