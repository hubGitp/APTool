using System.Globalization;
using Microsoft.Data.Sqlite;

namespace XingYuan.Core.Storage;

/// <summary>
/// 3-4 抽卡历史库的 schema（版本 1）：一批导入一张表、每条记录一行，撤销只标记批次。
///
/// <para>
/// 两张表的职责是分开的：<c>history_batches</c> 记「这次导入是什么、可不可信」，
/// <c>history_records</c> 记事实本身。撤销某批只把批次的 <c>revoked_at</c> 置值，
/// 记录行原地留着——统计按「批次未撤销」过滤，事后还能查回原始证据。
/// 物理删行会把「用户撤销过一次」这件事也一起删掉，再想复核就没有依据了。
/// </para>
///
/// <para>
/// 这里只管 DDL 与时间戳口径，不开库、不碰 <c>business_meta</c>：打开与版本门禁一律走
/// <see cref="BusinessStore.Open(AccountScope, string, XingYuan.Core.Logging.AgentLog?, BusinessStoreMode)"/>，
/// schema 版本的记账留在 <c>business_meta.schema_version</c>（<see cref="HistorySchema.Version"/> 是历史库自己的版本号，
/// 与业务库的 schema 版本是两件事，不要混写）。
/// </para>
/// </summary>
public static class HistorySchema
{
    /// <summary>历史库 schema 版本。改表就 +1，并在迁移里给出旧版本的读取口径。</summary>
    public const int Version = 1;

    /// <summary>导入批次表。</summary>
    public const string BatchesTable = "history_batches";

    /// <summary>记录表。</summary>
    public const string RecordsTable = "history_records";

    /// <summary>批次主键（App 生成，与摘要一起构成幂等键）。</summary>
    public const string BatchId = "batch_id";

    public const string AccountId = "account_id";

    public const string RegionId = "region_id";

    /// <summary>来源命名空间（<c>json-v1</c> / <c>csv-v1</c> / OCR 批次口径）。</summary>
    public const string SourceNamespace = "source_namespace";

    /// <summary>写入时间（UTC ISO-8601）。</summary>
    public const string ImportedAt = "imported_at";

    /// <summary>本批实际写入的记录条数（去重后）。</summary>
    public const string RecordCount = "record_count";

    /// <summary>整批载荷的 SHA-256（小写十六进制），与 <see cref="BatchId"/> 一起判幂等。</summary>
    public const string Digest = "digest";

    /// <summary>撤销时间；<c>NULL</c> 表示该批仍在统计里。</summary>
    public const string RevokedAt = "revoked_at";

    /// <summary>记录自增主键（分页按它与时间做稳定排序）。</summary>
    public const string RecordId = "id";

    /// <summary>身份键：档案 + 服区 + 来源命名空间 + 来源编号；缺编号的行留 <c>NULL</c>。</summary>
    public const string IdentityKey = "identity_key";

    public const string Pool = "pool";

    public const string Item = "item";

    public const string Rarity = "rarity";

    /// <summary>抽取时间（UTC ISO-8601，见 <see cref="UtcFormat"/>）。</summary>
    public const string OccurredAt = "occurred_at";

    /// <summary>用户看到的原始时区偏移（分钟），用于还原本地时间。</summary>
    public const string OffsetMinutes = "offset_minutes";

    /// <summary>时间精度：0 秒级 / 1 分钟级（<see cref="XingYuan.Core.Gacha.GachaTimePrecision"/>）。</summary>
    public const string Precision = "precision";

    /// <summary>原始行文本；首版一律留 <c>NULL</c>（不把用户原文落库）。</summary>
    public const string RawLine = "raw_line";

    /// <summary>
    /// 时间戳口径：UTC、秒级、定宽。定宽才能直接按文本比较排序，
    /// 也才能让 <c>MIN/MAX(occurred_at)</c> 与字符串排序给出同一个答案。
    /// </summary>
    public const string UtcFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    /// <summary>建表语句（全部幂等）。顺序固定：先批次后记录，外键才有目标。</summary>
    private static readonly string[] Statements =
    [
        "CREATE TABLE IF NOT EXISTS history_batches(" +
        "batch_id TEXT PRIMARY KEY," +
        "account_id TEXT NOT NULL," +
        "region_id TEXT NOT NULL," +
        "source_namespace TEXT NOT NULL," +
        "imported_at TEXT NOT NULL," +
        "record_count INTEGER NOT NULL," +
        "digest TEXT NOT NULL," +
        "revoked_at TEXT NULL);",

        "CREATE TABLE IF NOT EXISTS history_records(" +
        "id INTEGER PRIMARY KEY AUTOINCREMENT," +
        "batch_id TEXT NOT NULL REFERENCES history_batches(batch_id) ON DELETE CASCADE," +
        "identity_key TEXT NULL," +
        "pool TEXT NOT NULL," +
        "item TEXT NOT NULL," +
        "rarity INTEGER NOT NULL," +
        "occurred_at TEXT NOT NULL," +
        "offset_minutes INTEGER NOT NULL," +
        "precision INTEGER NOT NULL," +
        "raw_line TEXT NULL);",

        // 同身份只允许一行：跨批重复导入同一批来源编号时靠它兜底（写入用 INSERT OR IGNORE）。
        // 缺编号的行不参与（identity_key IS NULL 的行不进这个部分索引）。
        "CREATE UNIQUE INDEX IF NOT EXISTS history_records_identity " +
        "ON history_records(identity_key) WHERE identity_key IS NOT NULL;",

        "CREATE INDEX IF NOT EXISTS history_records_batch ON history_records(batch_id);",

        // 覆盖区间、缺口、分页排序都吃这条索引；统计按时间顺序扫。
        "CREATE INDEX IF NOT EXISTS history_records_occurred ON history_records(occurred_at, id);",

        "CREATE INDEX IF NOT EXISTS history_records_pool ON history_records(pool, item);",

        "CREATE INDEX IF NOT EXISTS history_records_rarity ON history_records(rarity);",

        "CREATE INDEX IF NOT EXISTS history_batches_digest ON history_batches(digest);",
    ];

    /// <summary>
    /// 建表（幂等）。调用方负责把连接开在正确的作用域上，并保证写权限。
    /// 在事务里调用时把 <paramref name="transaction"/> 一起传进来：Microsoft.Data.Sqlite 要求
    /// 连接上有未提交事务时命令必须显式挂到该事务上，否则直接拒绝执行。
    /// </summary>
    public static void Ensure(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        foreach (var sql in Statements)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Transaction = transaction;
            command.ExecuteNonQuery();
        }
    }

    /// <summary>两张表是否都已存在（用来避免每次打开都白跑一遍 DDL、把 write_commits 顶起来）。</summary>
    internal static bool Exists(SqliteConnection connection, SqliteTransaction? transaction = null)
        => TableExists(connection, transaction, BatchesTable) && TableExists(connection, transaction, RecordsTable);

    /// <summary>UTC 时间戳文本（<see cref="UtcFormat"/>）。</summary>
    public static string FormatUtc(DateTimeOffset value)
        => value.ToUniversalTime().ToString(UtcFormat, CultureInfo.InvariantCulture);

    /// <summary>读回 <see cref="FormatUtc"/> 写下的时间戳；读不出来返回 <c>false</c>（不猜成 1970）。</summary>
    public static bool TryParseUtc(string? text, out DateTimeOffset value)
        => DateTimeOffset.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out value);

    private static bool TableExists(SqliteConnection connection, SqliteTransaction? transaction, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name=$name;";
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$name", table);
        return Convert.ToInt64(command.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture) > 0;
    }
}
