using System.Globalization;
using Microsoft.Data.Sqlite;
using XingYuan.Core.Gacha;
using XingYuan.Core.Hosting;
using XingYuan.Core.Logging;

namespace XingYuan.Core.Storage;

// 3-4「2B Worker 历史库」的写入与统计：提交、撤销、汇总、分页查询。
//
// 为什么落在 Core 而不是 Worker：这一层只用 BCL + SQLite，不碰管道、不碰宿主状态；
// 放在 Core 才能让 tests/XingYuan.Tests.Smoke（只引用 Core）断言的就是发布出去的那一份代码。
// Worker 的 HistoryStore / HistoryApi 只做接线与生命周期（开哪个作用域的库、暂存在哪）。

/// <summary>一次提交的去向。</summary>
public enum HistoryCommitStatus
{
    /// <summary>写入成功（可能因跨批同身份被跳过若干条，见 <see cref="HistoryCommitOutcome.Skipped"/>）。</summary>
    Committed = 0,

    /// <summary>同批次同摘要重跑：幂等命中，本次没有写任何行。</summary>
    Duplicate = 1,

    /// <summary>被拒：<see cref="HistoryCommitOutcome.Reason"/> 是具名原因。</summary>
    Rejected = 2,
}

/// <summary>提交结果。<see cref="Reason"/> 只在 <see cref="HistoryCommitStatus.Rejected"/> 时非空。</summary>
/// <param name="Status">去向。</param>
/// <param name="Written">本次真正落库的条数。</param>
/// <param name="Skipped">因「同身份已在库里」被跳过的条数（不是错误：那是重复导入的证据）。</param>
/// <param name="Reason">具名原因（<c>history-*</c> / <c>business-*</c>）。</param>
public sealed record HistoryCommitOutcome(HistoryCommitStatus Status, int Written, int Skipped, string? Reason)
{
    /// <summary>没有被拒就为 <c>true</c>（幂等命中也算成功）。</summary>
    public bool Ok => Status != HistoryCommitStatus.Rejected;

    /// <summary>被拒。</summary>
    public static HistoryCommitOutcome Reject(string reason) => new(HistoryCommitStatus.Rejected, 0, 0, reason);
}

/// <summary>一次已核对完的整批记录（暂存层与提交层之间的交接物）。</summary>
public sealed record HistoryStagedBatch(
    string BatchId, string SourceNamespace, string Digest, int DeclaredCount, IReadOnlyList<GachaRecord> Records);

/// <summary>查询/统计的筛选条件。字段全空＝该作用域内所有未撤销批次的记录。</summary>
public sealed record HistoryFilter
{
    /// <summary>卡池标识（精确匹配，不做大小写归一）。</summary>
    public string? Pool { get; init; }

    /// <summary>物品名（精确匹配）。</summary>
    public string? Item { get; init; }

    /// <summary>稀有度。</summary>
    public GachaRarity? Rarity { get; init; }

    /// <summary>时间下界（含）。</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>时间上界（含）。</summary>
    public DateTimeOffset? To { get; init; }

    /// <summary>是否把已撤销批次的记录也算进来（诊断与「撤销前长什么样」用）。</summary>
    public bool IncludeRevoked { get; init; }
}

/// <summary>分页查询返回的一行。</summary>
public sealed record HistoryRecordRow(
    long Id,
    string BatchId,
    string SourceNamespace,
    string? IdentityKey,
    string PoolId,
    string ItemName,
    GachaRarity Rarity,
    DateTimeOffset OccurredAt,
    int OffsetMinutes,
    GachaTimePrecision Precision);

/// <summary>分布里的一个桶（卡池 / 物品 / 稀有度）。</summary>
public sealed record HistoryBucket(string Key, long Count);

/// <summary>
/// 统计汇总。分母只含「未撤销批次 + 通过筛选」的记录：把用户明确撤销过的批次算进分母，
/// 统计出来的概率就是错的，而且错得看不出来。
/// </summary>
/// <param name="Total">样本总数。</param>
/// <param name="Pools">按卡池分布（条数降序）。</param>
/// <param name="Items">按物品分布（条数降序）。</param>
/// <param name="Rarities">按稀有度分布（稀有度降序）。</param>
/// <param name="Earliest">覆盖区间起点。</param>
/// <param name="Latest">覆盖区间终点。</param>
/// <param name="MedianGapSeconds">相邻抽取间隔的中位数（秒）；只在连续片段内计算，样本不足为 <c>null</c>。</param>
/// <param name="GapCount">缺口数：相邻间隔超过 <see cref="HistoryLedger.DefaultGapThreshold"/> 的位置个数。</param>
/// <param name="MeanGapSeconds">相邻抽取间隔的均值（秒）；与中位数同一批样本，样本不足同样给 <c>null</c> 而不是 0。</param>
/// <param name="IntervalSamples">参与间隔统计的样本数（0 表示样本不足，此时中位数与均值都是 <c>null</c>）。</param>
public sealed record HistorySummary(
    long Total,
    IReadOnlyList<HistoryBucket> Pools,
    IReadOnlyList<HistoryBucket> Items,
    IReadOnlyList<HistoryBucket> Rarities,
    DateTimeOffset? Earliest,
    DateTimeOffset? Latest,
    double? MedianGapSeconds,
    int GapCount,
    double? MeanGapSeconds = null,
    int IntervalSamples = 0);

/// <summary>分页结果。<see cref="Total"/> 是满足筛选条件的总条数，不是本页条数。</summary>
public sealed record HistoryPage(long Total, int Offset, int Limit, IReadOnlyList<HistoryRecordRow> Rows);

/// <summary>
/// 批次列表里的一行（历史页的「导入批次 / 撤销」入口用）。
/// 只做读取：撤销仍然只走 <see cref="HistoryLedger.Revoke"/>，避免两个地方各写一份事务。
/// </summary>
/// <param name="BatchId">批次 ID（App 生成，与摘要一起构成幂等键）。</param>
/// <param name="SourceNamespace">来源命名空间（<c>json-v1</c> / <c>csv-v1</c> …）。</param>
/// <param name="ImportedAt">写入时间（UTC）；库里时间戳读不出来时是 <see cref="DateTimeOffset.MinValue"/>。</param>
/// <param name="RecordCount">本批实际写入的记录条数（去重后）。</param>
/// <param name="Revoked">该批是否已撤销。</param>
/// <param name="RevokedAt">撤销时间；未撤销或时间读不出来为 <c>null</c>。</param>
public sealed record HistoryBatchRow(
    string BatchId,
    string SourceNamespace,
    DateTimeOffset ImportedAt,
    long RecordCount,
    bool Revoked,
    DateTimeOffset? RevokedAt)
{
    /// <summary>可撤销标志：还没撤销且确有记录（空批次没有可撤销的归属）。</summary>
    public bool Revocable => !Revoked && RecordCount > 0;
}

/// <summary>
/// 历史库的读写门面：一个 <see cref="BusinessStore"/>（kind = <c>history</c>）上的一次业务提交＝一个事务。
///
/// <para>
/// 不变式：
/// <list type="number">
/// <item>同一 <c>batch_id</c> + 同一摘要 → <see cref="HistoryCommitStatus.Duplicate"/>，不重复写；</item>
/// <item>同一 <c>batch_id</c> + 不同摘要 → 拒绝 + <c>history-batch-conflict</c>；</item>
/// <item>撤销只置 <c>revoked_at</c>，不物理删行；统计与查询默认过滤掉已撤销批次。</item>
/// </list>
/// </para>
/// </summary>
public sealed partial class HistoryLedger
{
    /// <summary>分页上限：一次最多给 500 行，避免一条命令把 10 万条塞进管道。</summary>
    public const int MaxPageSize = 500;

    /// <summary>缺口阈值：相邻两条记录间隔超过它就算一处缺口（覆盖不连续）。</summary>
    public static readonly TimeSpan DefaultGapThreshold = TimeSpan.FromMinutes(30);

    private const string Join = " FROM history_records r JOIN history_batches b ON b.batch_id = r.batch_id";

    private readonly BusinessStore _store;
    private readonly AgentLog? _log;

    public HistoryLedger(BusinessStore store, AgentLog? log = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _log = log;
    }

    /// <summary>底层业务库（查路径、诊断用）。</summary>
    public BusinessStore Store => _store;

    /// <summary>作用域（档案 + 服区），写入时落到批次行上。</summary>
    public AccountScope Scope => _store.Scope;

    /// <summary>
    /// 建表（幂等）。表已经齐了就一行 DDL 都不跑：每次打开都走一遍 <c>BeginWrite</c> 会把
    /// <c>write_commits</c> 顶起来，那会让「空库可原地迁移」永远判成「目标库已脏」。
    /// </summary>
    /// <returns>本次是否真的建了表。</returns>
    public static bool EnsureSchema(BusinessStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (store.Read(db => HistorySchema.Exists(db))) return false;
        using var write = store.BeginWrite();
        HistorySchema.Ensure(write.Connection, write.Transaction);
        write.Commit();
        return true;
    }

    /// <summary>
    /// 提交一整批。单事务：要么整批可查，要么一行不落。
    /// <paramref name="importedAt"/> 只在测试里注入固定时间，正常留 <c>null</c>（用当前 UTC）。
    /// </summary>
    public HistoryCommitOutcome Commit(
        string batchId,
        IReadOnlyList<GachaRecord> records,
        string sourceNamespace,
        string digest,
        DateTimeOffset? importedAt = null)
    {
        if (string.IsNullOrWhiteSpace(batchId)) return HistoryCommitOutcome.Reject("history-batch-invalid");
        if (string.IsNullOrWhiteSpace(digest)) return HistoryCommitOutcome.Reject("history-batch-invalid");
        if (string.IsNullOrWhiteSpace(sourceNamespace)) return HistoryCommitOutcome.Reject("history-batch-invalid");
        if (records is null || records.Count == 0) return HistoryCommitOutcome.Reject("history-batch-empty");
        foreach (var record in records)
        {
            if (record is null || string.IsNullOrWhiteSpace(record.PoolId) || string.IsNullOrWhiteSpace(record.ItemName))
            {
                return HistoryCommitOutcome.Reject("history-record-invalid");
            }
        }

        var scope = _store.Scope;
        var written = 0;
        try
        {
            using var write = _store.BeginWrite();
            if (ReadBatch(write.Connection, write.Transaction, batchId) is { } existing)
            {
                // 不提交：本次一行都没写，Dispose 的回滚就是放掉事务。
                return string.Equals(existing.Digest, digest, StringComparison.Ordinal)
                    ? new HistoryCommitOutcome(HistoryCommitStatus.Duplicate, 0, 0, null)
                    : HistoryCommitOutcome.Reject("history-batch-conflict");
            }

            written = Insert(write, scope, batchId, records, sourceNamespace, digest, importedAt ?? DateTimeOffset.UtcNow);
            write.Commit();
        }
        catch (BusinessStoreException ex)
        {
            // 只读库 / 需要迁移 / 原生库缺失：原因原样上报，不在这里重新编一个。
            _log?.Warn($"history ledger: 提交被拒（{ex.Reason}）：{batchId}");
            return HistoryCommitOutcome.Reject(ex.Reason);
        }
        catch (SqliteException ex)
        {
            _log?.Error($"history ledger: 提交失败（sqlite {ex.SqliteErrorCode}）：{ex.Message}");
            return HistoryCommitOutcome.Reject("history-commit-failed");
        }

        var skipped = records.Count - written;
        if (skipped > 0) _log?.Warn($"history ledger: 批次 {batchId} 有 {skipped} 条同身份已在库里，本次跳过");
        _log?.Info($"history ledger: 批次 {batchId} 提交 {written} 条（跳过 {skipped}）");
        return new HistoryCommitOutcome(HistoryCommitStatus.Committed, written, skipped, null);
    }

    /// <summary>暂存层核对完后调用：把「已核对整批」交给同一个提交入口。</summary>
    public HistoryCommitOutcome Commit(HistoryStagedBatch batch, DateTimeOffset? importedAt = null)
    {
        ArgumentNullException.ThrowIfNull(batch);
        return Commit(batch.BatchId, batch.Records, batch.SourceNamespace, batch.Digest, importedAt);
    }

    /// <summary>
    /// 撤销一批：只把 <c>revoked_at</c> 置值，记录行原地留着。
    /// 幂等（重复撤销同一批仍返回 <c>true</c> 且不留原因）；批次不存在给 <c>history-batch-missing</c>。
    /// </summary>
    public bool Revoke(string batchId, out string? reason)
    {
        reason = null;
        if (string.IsNullOrWhiteSpace(batchId))
        {
            reason = "history-batch-invalid";
            return false;
        }

        try
        {
            using var write = _store.BeginWrite();
            var changed = Execute(
                write.Connection, write.Transaction,
                "UPDATE history_batches SET revoked_at=$at WHERE batch_id=$id AND revoked_at IS NULL;",
                ("$at", HistorySchema.FormatUtc(DateTimeOffset.UtcNow)), ("$id", batchId));
            if (changed == 0 && ScalarLong(
                    write.Connection, write.Transaction,
                    "SELECT count(*) FROM history_batches WHERE batch_id=$id;", ("$id", batchId)) == 0)
            {
                reason = "history-batch-missing";
                return false;
            }

            write.Commit();
            _log?.Info($"history ledger: 批次 {batchId} 已撤销（记录保留，统计不再计入）");
            return true;
        }
        catch (BusinessStoreException ex)
        {
            reason = ex.Reason;
            return false;
        }
        catch (SqliteException ex)
        {
            _log?.Error($"history ledger: 撤销失败（sqlite {ex.SqliteErrorCode}）：{ex.Message}");
            reason = "history-revoke-failed";
            return false;
        }
    }

    /// <summary>总数、分布、覆盖区间、间隔中位数、缺口数。<paramref name="filter"/> 为空＝该作用域全部。</summary>
    public HistorySummary Summarize(HistoryFilter? filter = null) => _store.Read(db => SummarizeCore(db, filter));

    /// <summary>分页查询（抽取时间倒序、同时间按 id 倒序，跨页不跳行）。</summary>
    public HistoryPage Query(int offset, int limit, HistoryFilter? filter = null)
    {
        var safeOffset = Math.Max(0, offset);
        var safeLimit = Math.Clamp(limit, 1, MaxPageSize);
        return _store.Read(db => QueryCore(db, safeOffset, safeLimit, filter));
    }

    /// <summary>
    /// 最近导入的批次（写入时间倒序）。<paramref name="limit"/> 夹到 1..<see cref="MaxPageSize"/>：
    /// 批次列表是「撤销入口」，不是全库导出，一次给太多只会让管道多背几十 KB。
    /// </summary>
    public IReadOnlyList<HistoryBatchRow> Batches(int limit = 50)
        => _store.Read(db => BatchesCore(db, Math.Clamp(limit, 1, MaxPageSize)));

    // ── 写入 ────────────────────────────────────────────────────────────────

    private int Insert(
        BusinessWrite write,
        AccountScope scope,
        string batchId,
        IReadOnlyList<GachaRecord> records,
        string sourceNamespace,
        string digest,
        DateTimeOffset importedAt)
    {
        Execute(
            write.Connection, write.Transaction,
            "INSERT INTO history_batches(batch_id,account_id,region_id,source_namespace,imported_at,record_count,digest,revoked_at) " +
            "VALUES($id,$account,$region,$namespace,$at,$count,$digest,NULL);",
            ("$id", batchId),
            ("$account", scope.AccountId),
            ("$region", scope.RegionId),
            ("$namespace", sourceNamespace),
            ("$at", HistorySchema.FormatUtc(importedAt)),
            ("$count", records.Count),
            ("$digest", digest));

        using var insert = write.Connection.CreateCommand();
        insert.Transaction = write.Transaction;
        // OR IGNORE 只兜「同身份已在库里」这一种冲突（部分唯一索引）；其余非法值在读之前就挡住了。
        insert.CommandText =
            "INSERT OR IGNORE INTO history_records(batch_id,identity_key,pool,item,rarity,occurred_at,offset_minutes,precision,raw_line) " +
            "VALUES($batch,$key,$pool,$item,$rarity,$at,$offset,$precision,NULL);";
        var pBatch = insert.Parameters.Add("$batch", SqliteType.Text);
        var pKey = insert.Parameters.Add("$key", SqliteType.Text);
        var pPool = insert.Parameters.Add("$pool", SqliteType.Text);
        var pItem = insert.Parameters.Add("$item", SqliteType.Text);
        var pRarity = insert.Parameters.Add("$rarity", SqliteType.Integer);
        var pAt = insert.Parameters.Add("$at", SqliteType.Text);
        var pOffset = insert.Parameters.Add("$offset", SqliteType.Integer);
        var pPrecision = insert.Parameters.Add("$precision", SqliteType.Integer);

        var written = 0;
        foreach (var record in records)
        {
            pBatch.Value = batchId;
            // 缺来源编号就没有稳定身份：留 NULL，绝不拿「卡池+物品+时间」凑一个假身份。
            pKey.Value = (object?)GachaDedupe.IdentityKey(scope.AccountId, record) ?? DBNull.Value;
            pPool.Value = record.PoolId;
            pItem.Value = record.ItemName;
            pRarity.Value = (int)record.Rarity;
            pAt.Value = HistorySchema.FormatUtc(record.OccurredAt);
            pOffset.Value = record.OriginalOffsetMinutes;
            pPrecision.Value = (int)record.Precision;
            written += insert.ExecuteNonQuery();
        }

        Execute(
            write.Connection, write.Transaction,
            "UPDATE history_batches SET record_count=$count WHERE batch_id=$id;",
            ("$count", written), ("$id", batchId));
        return written;
    }

    private static (string Digest, long RecordCount)? ReadBatch(SqliteConnection db, SqliteTransaction? tx, string batchId)
    {
        using var command = Command(
            db, tx, "SELECT digest, record_count FROM history_batches WHERE batch_id=$id;",
            new (string Name, object Value)[] { ("$id", batchId) });
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), reader.GetInt64(1)) : null;
    }
    // ── SQL 小工具 ──────────────────────────────────────────────────────────

    private static SqliteCommand Command(
        SqliteConnection db, SqliteTransaction? tx, string sql, IEnumerable<(string Name, object Value)> args)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        // 连接上有未提交事务时必须显式挂上去，否则 Microsoft.Data.Sqlite 直接拒绝执行。
        command.Transaction = tx;
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value);
        return command;
    }

    private static int Execute(
        SqliteConnection db, SqliteTransaction? tx, string sql, params (string Name, object Value)[] args)
    {
        using var command = Command(db, tx, sql, args);
        return command.ExecuteNonQuery();
    }

    private static long ScalarLong(
        SqliteConnection db, SqliteTransaction? tx, string sql, params (string Name, object Value)[] args)
    {
        using var command = Command(db, tx, sql, args);
        return Convert.ToInt64(command.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
    }
}
