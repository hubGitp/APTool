using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using XingYuan.Core.Logging;

namespace XingYuan.Core.Storage;

/// <summary>
/// <see cref="SqliteRunStore"/> 的「结构与开库」这半边：建表语句、完整性校验、版本门槛，以及只用连接、
/// 不碰实例状态的几个小工具。
///
/// 拆成 partial 的理由只有一条：主文件已顶到 600 行硬红线，而「表结构 + 开库」是纯常量与一次性动作，
/// 与「单连接 + 单锁」的读写路径没有共享状态。拆的是文件的长度，不是不变式——连接与锁仍然只由
/// <see cref="SqliteRunStore"/> 那半边持有，两边是同一个类。
/// </summary>
public sealed partial class SqliteRunStore
{
    /// <summary>库结构版本，写进 <c>meta</c>；将来迁移时靠它判断要不要升级。</summary>
    public const int SchemaVersion = 1;

    /// <summary>
    /// meta 先单独建：`schema_version` 必须在动任何业务表之前读出来。
    /// 否则低版本程序打开高版本库时，`CREATE TABLE IF NOT EXISTS` 会往别人的库里塞自己的表。
    /// </summary>
    private const string MetaSchema = """
        CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
        """;

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS runs(
            run_id     TEXT PRIMARY KEY,
            task_id    TEXT NOT NULL,
            status     INTEGER NOT NULL,
            error      TEXT NULL,
            started_at TEXT NOT NULL,
            ended_at   TEXT NULL,
            has_end    INTEGER NOT NULL DEFAULT 0
        );
        CREATE TABLE IF NOT EXISTS steps(
            run_id  TEXT NOT NULL,
            step_id TEXT NOT NULL,
            status  INTEGER NOT NULL,
            detail  TEXT NULL,
            at      TEXT NOT NULL,
            PRIMARY KEY(run_id, step_id)
        );
        CREATE INDEX IF NOT EXISTS steps_at ON steps(run_id, at);
        -- runs_started：ORDER BY started_at DESC 的排序索引（「继续上次」按开始时间倒序取候选）。
        CREATE INDEX IF NOT EXISTS runs_started ON runs(started_at);
        -- steps_status：候选行的 EXISTS / COUNT 全按 (run_id,status) 查。缺这条时，一堆
        -- 「起来了但一步没成」的运行会把扫描拖成对 steps 的逐行聚合（实测 20k 运行 241ms → 53ms）。
        CREATE INDEX IF NOT EXISTS steps_status ON steps(run_id, status);
        -- events 只追加、按 run_id 查的时间线：不需要「id 永不复用」，所以刻意不写 AUTOINCREMENT
        -- （它会每次插入多写一行 sqlite_sequence，还禁用最小 rowid 优化）。
        CREATE TABLE IF NOT EXISTS events(
            id      INTEGER PRIMARY KEY,
            run_id  TEXT NOT NULL,
            kind    TEXT NOT NULL,
            step_id TEXT NULL,
            status  INTEGER NOT NULL,
            detail  TEXT NULL,
            at      TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS events_run ON events(run_id, id);
        """;

    /// <summary>开库耗时超过这条线就升级成 WARN：正常是毫秒级。</summary>
    private const int OpenSlowMs = 100;

    /// <summary>quick_check 单独超过这条线就 WARN：库大了要治理，但检查本身不能省（见上面 1-9 的理由）。</summary>
    private const int CheckSlowMs = 150;

    /// <summary>
    /// 打开（或新建）库并做完整性检查。打不开、检查未通过、原生库缺失都会抛出来——
    /// 由 <see cref="RunLedgerStores"/> 决定改名留证并回退 JSONL，这里不做静默兜底。
    /// <paramref name="log"/> 只用来记录开库耗时（超过 100 ms 掏 WARN）：它压在 Worker 构造函数里，
    /// 和 App 的 10 秒握手同一条路径，慢下来必须能在日志里看见。
    /// </summary>
    public static SqliteRunStore Open(string dbPath, AgentLog? log = null)
    {
        var dir = Path.GetDirectoryName(dbPath);
        if (dir is { Length: > 0 }) Directory.CreateDirectory(dir);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            // 不用连接池：Worker 单实例单连接，池化只会让 Dispose 之后还有句柄挂着。
            Pooling = false,
            DefaultTimeout = 5,
        };

        var db = new SqliteConnection(builder.ToString());
        try
        {
            var watch = Stopwatch.StartNew();
            db.Open();
            Exec(db, "PRAGMA journal_mode=WAL;");
            Exec(db, "PRAGMA synchronous=NORMAL;");
            Exec(db, "PRAGMA busy_timeout=5000;");
            Exec(db, "PRAGMA temp_store=MEMORY;");

            // 库损坏必须在「写第一条之前」发现：带着坏库继续写，等于把可复盘的证据覆盖掉。
            //
            // 这里无条件全扫，不看「上次是否非正常退出」——App 关窗口是 Kill Worker（不走 Dispose），
            // -wal/-shm 永远留在盘上，那个判据在生产上恒为真；而它一旦为假（比如 WAL 被外部工具
            // checkpoint 清掉），页级损坏的库就能通过 sqlite_master 探活、被接受、被继续写。
            // 成本随库体积线性涨，所以把耗时打进日志、超预算升 WARN，而不是把检查省掉。
            var checkWatch = Stopwatch.StartNew();
            var check = Scalar(db, "PRAGMA quick_check;");
            checkWatch.Stop();
            // 单独计时：这一段随库体积线性涨，是整个开库成本里唯一会「悄悄变慢」的部分。
            var checkMs = checkWatch.ElapsedMilliseconds;
            if (!string.Equals(check, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"quick_check 未通过：{check}");
            }

            // meta 只在「库里确实没有这张表」时才建：先只读 sqlite_master 判断，
            // 免得往高版本（或别的程序）的库里塞自己的表。
            if (!HasMetaTable(db)) Exec(db, MetaSchema);

            var storedVersion = SchemaVersionOn(db);
            if (storedVersion is > SchemaVersion)
            {
                // 高版本库：结构可能已经变过，按自己的结构去写只会把用户数据写坏。
                // 抛 InvalidDataException 走「降级但按 db-corrupt 留证」那条已修好的路径，用户还能自救。
                throw new InvalidDataException($"schema_version={storedVersion} 高于本程序支持的 {SchemaVersion}");
            }

            Exec(db, Schema);
            // 只有「还没写过版本」的库才补写；已有版本绝不覆盖（否则下一个版本读到的永远是当前版本）。
            if (storedVersion is null) SetMetaOn(db, "schema_version", SchemaVersion.ToString(CultureInfo.InvariantCulture));
            // storedVersion < SchemaVersion：库结构版本低于当前程序，将来在这里逐级迁移（本期没有 v0 库）。

            watch.Stop();
            var took = watch.ElapsedMilliseconds;
            var pages = Scalar(db, "PRAGMA page_count;");
            var free = Scalar(db, "PRAGMA freelist_count;");
            var opened = $"run store: open {dbPath} quick_check=full cc={checkMs}ms " +
                $"schema={storedVersion?.ToString(CultureInfo.InvariantCulture) ?? "new"} " +
                $"pages={pages} free={free} took={took}ms";
            if (took >= OpenSlowMs) log?.Warn(opened + $"（超过 {OpenSlowMs}ms 预算，会拖慢与 App 的握手）");
            else if (checkMs >= CheckSlowMs) log?.Warn(opened + $"（quick_check 超过 {CheckSlowMs}ms：库大了，等维护把它压下来）");
            else log?.Info(opened);

            return new SqliteRunStore(db, dbPath, log);
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    /// <summary>只读判断库里有没有 <c>meta</c> 表：建表前必须先问，不能反过来。</summary>
    private static bool HasMetaTable(SqliteConnection db)
        => Scalar(db, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='meta';") is { } count
            && count != "0";

    /// <summary>库结构版本：<c>null</c> = 本程序之前建的、还没写过版本号的库。</summary>
    private static int? SchemaVersionOn(SqliteConnection db)
    {
        using var cmd = Command(db, null, "SELECT value FROM meta WHERE key=$k", ("$k", "schema_version"));
        try
        {
            return cmd.ExecuteScalar() is string text && int.TryParse(text, CultureInfo.InvariantCulture, out var version)
                ? version
                : null;
        }
        catch (SqliteException ex)
        {
            // meta 表在、但列不是 key/value：这不是本程序写的库。按「结构不认识」拒绝，
            // 让它走改名留证那条路，而不是带着一份陌生的 meta 继续猜版本号。
            throw new InvalidDataException($"meta 表结构与本程序不符：{ex.Message}", ex);
        }
    }

    /// <summary>写 meta：覆盖式（结构版本将来要能被升级写高，`INSERT OR IGNORE` 会永远停在第一次那个值）。</summary>
    private static void SetMetaOn(SqliteConnection db, string key, string value)
    {
        using var cmd = Command(db, null,
            "INSERT INTO meta(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
            ("$k", key), ("$v", value));
        cmd.ExecuteNonQuery();
    }

    private static void Exec(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static string? Scalar(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar()?.ToString();
    }
}
