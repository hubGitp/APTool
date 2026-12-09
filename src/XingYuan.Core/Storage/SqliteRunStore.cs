using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using XingYuan.Core.Tasks;

namespace XingYuan.Core.Storage;

/// <summary>
/// 运行台账的 SQLite 实现（1-9）：`journal_mode=WAL`，提交即事实，内存只是缓存镜像。
///
/// 与 JSONL 的三处语义差异，都是本批的目的：
/// 1. 没有 200k 行 / 8MB 上限——`TryLoadLedger` 只会给 `not-found` / `ledger-unreadable` 两个原因，
///    不再有 `ledger-too-large`（超长运行不再被判“不可续”）。
/// 2. 启动回放 = 开库 + `quick_check` + 统计，不扫一堆文件。
/// 3. 同一 stepId 用 UPSERT 落一行（最后一条为准），步骤表天然去重。
///
/// 耐久档位对齐 JSONL 的三档：默认 `synchronous=NORMAL`（进程被杀不丢已提交事务，仅在断电时
/// 可能丢最近几个提交），`run.end` 与 <see cref="SetStrictFsync"/> 提升到 `FULL`（掉电也不丢）。
/// 不可逆步骤的任务靠 strict 逐条提交——重放一次“卖错东西”就是事故。
/// </summary>
public sealed class SqliteRunStore : IRunLedgerStore
{
    /// <summary>库结构版本，写进 <c>meta</c>；将来迁移时靠它判断要不要升级。</summary>
    public const int SchemaVersion = 1;

    /// <summary>时间统一 ISO-8601 带偏移往返：本地时区漂移不该改变步骤顺序。</summary>
    private const string TimeFormat = "O";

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
        CREATE TABLE IF NOT EXISTS events(
            id      INTEGER PRIMARY KEY AUTOINCREMENT,
            run_id  TEXT NOT NULL,
            kind    TEXT NOT NULL,
            step_id TEXT NULL,
            status  INTEGER NOT NULL,
            detail  TEXT NULL,
            at      TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS events_run ON events(run_id, id);
        CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
        """;

    private readonly object _gate = new();
    private readonly SqliteConnection _db;
    private readonly HashSet<string> _strict = new(StringComparer.Ordinal);
    private bool _disposed;

    private SqliteRunStore(SqliteConnection db, string path)
    {
        _db = db;
        Info = new RunStoreInfo(RunLedgerKinds.Sqlite, path);
    }

    public RunStoreInfo Info { get; }

    /// <summary>
    /// 打开（或新建）库并做完整性检查。打不开、`quick_check` 未通过、原生库缺失都会抛出来——
    /// 由 <see cref="RunLedgerStores"/> 决定改名留证并回退 JSONL，这里不做静默兜底。
    /// </summary>
    public static SqliteRunStore Open(string dbPath)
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
            db.Open();
            Exec(db, "PRAGMA journal_mode=WAL;");
            Exec(db, "PRAGMA synchronous=NORMAL;");
            Exec(db, "PRAGMA busy_timeout=5000;");
            Exec(db, "PRAGMA temp_store=MEMORY;");

            // 库损坏必须在“写第一条之前”发现：带着坏库继续写，等于把可复盘的证据覆盖掉。
            var check = Scalar(db, "PRAGMA quick_check;");
            if (!string.Equals(check, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"quick_check 未通过：{check}");
            }

            Exec(db, Schema);
            SetMetaOn(db, "schema_version", SchemaVersion.ToString(CultureInfo.InvariantCulture));
            return new SqliteRunStore(db, dbPath);
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    public void RunStarted(string taskId, string runId)
    {
        lock (_gate)
        {
            var at = DateTimeOffset.Now;
            using var tx = _db.BeginTransaction();
            using (var cmd = Command(_db, tx,
                "INSERT INTO runs(run_id,task_id,status,error,started_at,ended_at,has_end) " +
                "VALUES($id,$task,$st,NULL,$at,NULL,0) " +
                // 同一 run 重开时保留最早的 started_at（与 JSONL 回读“第一条 run.start 为准”一致）。
                "ON CONFLICT(run_id) DO UPDATE SET task_id=excluded.task_id, status=excluded.status;",
                ("$id", runId), ("$task", taskId), ("$st", (int)TaskRunStatus.Running), ("$at", Format(at))))
            {
                cmd.ExecuteNonQuery();
            }

            AppendEvent(tx, "run.start", runId, taskId, TaskRunStatus.Running, null, at);
            tx.Commit();
        }
    }

    public void Step(string runId, string stepId, TaskRunStatus status, string? detail = null)
    {
        lock (_gate)
        {
            var at = DateTimeOffset.Now;
            EnsureRun(runId, at);
            using var tx = _db.BeginTransaction();
            using (var cmd = Command(_db, tx,
                "INSERT INTO steps(run_id,step_id,status,detail,at) VALUES($id,$step,$st,$detail,$at) " +
                "ON CONFLICT(run_id,step_id) DO UPDATE SET status=excluded.status, detail=excluded.detail, at=excluded.at;",
                ("$id", runId), ("$step", stepId), ("$st", (int)status), ("$detail", detail), ("$at", Format(at))))
            {
                cmd.ExecuteNonQuery();
            }

            AppendEvent(tx, "step", runId, stepId, status, detail, at);
            tx.Commit();
        }
    }

    public void RunFinished(string runId, TaskRunStatus status, string? error = null)
    {
        lock (_gate)
        {
            var at = DateTimeOffset.Now;
            // 收尾必须掉电也不丢：这一步之前提升到 FULL，提交之后退回 NORMAL。
            Sync(true);
            using var tx = _db.BeginTransaction();
            using (var cmd = Command(_db, tx,
                "INSERT INTO runs(run_id,task_id,status,error,started_at,ended_at,has_end) " +
                "VALUES($id,'',$st,$err,$at,$at,1) " +
                "ON CONFLICT(run_id) DO UPDATE SET status=excluded.status, error=excluded.error, " +
                "ended_at=excluded.ended_at, has_end=1;",
                ("$id", runId), ("$st", (int)status), ("$err", error), ("$at", Format(at))))
            {
                cmd.ExecuteNonQuery();
            }

            AppendEvent(tx, "run.end", runId, string.Empty, status, error, at);
            tx.Commit();
            _strict.Remove(runId);
            if (_strict.Count == 0) Sync(false);
        }
    }

    public void SetStrictFsync(string runId)
    {
        lock (_gate)
        {
            _strict.Add(runId);
            Sync(true);
        }
    }

    public IReadOnlyList<StepCheckpoint> LoadCheckpoints(string runId)
        => TryLoadLedger(runId, out var ledger, out _) ? ledger.Steps : Array.Empty<StepCheckpoint>();

    public bool TryLoadLedger(string runId, out RunLedger ledger, out string? reason)
    {
        ledger = null!;
        reason = null;
        lock (_gate)
        {
            try
            {
                RunRecord? record = null;
                var hasEnd = false;
                using (var cmd = Command(_db, null,
                    "SELECT task_id,status,error,started_at,ended_at,has_end FROM runs WHERE run_id=$id", ("$id", runId)))
                using (var reader = cmd.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        hasEnd = reader.GetInt32(5) != 0;
                        record = new RunRecord(
                            reader.GetString(0),
                            runId,
                            hasEnd ? (TaskRunStatus)reader.GetInt32(1) : TaskRunStatus.Canceled,
                            // 没有 run.end 就是上一进程没收尾：一律“中断且可续”，与 JSONL 回读同口径。
                            hasEnd ? Nullable(reader, 2) : "interrupted",
                            ParseTime(reader.GetString(3)),
                            reader.IsDBNull(4) ? null : ParseTime(reader.GetString(4)));
                    }
                }

                var steps = new List<StepCheckpoint>();
                using (var cmd = Command(_db, null,
                    "SELECT step_id,status,detail,at FROM steps WHERE run_id=$id ORDER BY at, rowid", ("$id", runId)))
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        steps.Add(new StepCheckpoint(
                            runId,
                            reader.GetString(0),
                            (TaskRunStatus)reader.GetInt32(1),
                            Nullable(reader, 2),
                            ParseTime(reader.GetString(3))));
                    }
                }

                if (record is null && steps.Count == 0)
                {
                    reason = "not-found";
                    return false;
                }

                record ??= new RunRecord(string.Empty, runId, TaskRunStatus.Canceled, "interrupted", DateTimeOffset.MinValue, null);
                ledger = new RunLedger(record, steps, hasEnd);
                return true;
            }
            catch (SqliteException)
            {
                // 读不出来就明确说读不出来：绝不返回部分步骤（宁可不续，不可少跑）。
                reason = "ledger-unreadable";
                return false;
            }
        }
    }

    public IReadOnlyList<RunSummary> RecentRuns(int max = 5)
    {
        if (max <= 0) return Array.Empty<RunSummary>();
        lock (_gate)
        {
            var byRun = ReadStepsByRun();
            var list = new List<RunSummary>();
            using var cmd = Command(_db, null,
                "SELECT run_id,task_id,status,error,started_at,ended_at,has_end FROM runs ORDER BY started_at DESC");
            using var reader = cmd.ExecuteReader();
            while (reader.Read() && list.Count < max)
            {
                var runId = reader.GetString(0);
                var hasEnd = reader.GetInt32(6) != 0;
                byRun.TryGetValue(runId, out var steps);
                var done = steps?.Count(s => s.Status == TaskRunStatus.Succeeded) ?? 0;
                // 零步骤的运行不进列表：拒绝类台账（任务没起来）列出来只会误导“继续上次”。
                if (done == 0) continue;

                list.Add(new RunSummary(
                    new RunRecord(
                        reader.GetString(1),
                        runId,
                        hasEnd ? (TaskRunStatus)reader.GetInt32(2) : TaskRunStatus.Canceled,
                        hasEnd ? Nullable(reader, 3) : "interrupted",
                        ParseTime(reader.GetString(4)),
                        reader.IsDBNull(5) ? null : ParseTime(reader.GetString(5))),
                    done,
                    hasEnd));
            }

            return list;
        }
    }

    /// <summary>
    /// 启动回放：库已经在 <see cref="Open"/> 里做过完整性检查，这里只需要把统计读出来。
    /// `Files=1` 是给日志口径用的（“一个库”对“N 个文件”），`BadLines` 在 SQLite 下恒为 0。
    /// </summary>
    public RebuildReport RebuildFromDisk(int maxFiles = 50)
    {
        _ = maxFiles; // 库是单个文件，这个参数在 SQLite 实现里没有意义，保留只为接口一致。
        var watch = Stopwatch.StartNew();
        lock (_gate)
        {
            var runs = 0;
            try
            {
                runs = int.Parse(Scalar(_db, "SELECT COUNT(*) FROM runs;") ?? "0", CultureInfo.InvariantCulture);
            }
            catch (SqliteException)
            {
                // 统计读不出来不影响台账可用性：日志里 runs=0 即可，真要诊断有 quick_check 的结论。
            }

            watch.Stop();
            return new RebuildReport(1, runs, 0, watch.ElapsedMilliseconds);
        }
    }

    /// <summary>
    /// 一次性导入：把一个 run 的事实写进库里（幂等）。返回 true 表示这次真的新插入了 run 行。
    /// 导入只迁 run / step 两级事实；事件级历史仍留在原 JSONL 文件里（文件不删，可回退可审计）。
    /// </summary>
    public bool Import(RunLedger ledger) => ImportAll(new[] { ledger }) > 0;

    /// <summary>单事务导入多份台账，返回新插入的 run 数。已存在的 run_id 一律跳过（`INSERT OR IGNORE`）。</summary>
    public int ImportAll(IEnumerable<RunLedger> ledgers)
    {
        lock (_gate)
        {
            var inserted = 0;
            using var tx = _db.BeginTransaction();
            foreach (var ledger in ledgers)
            {
                var record = ledger.Record;
                if (record.RunId.Length == 0) continue;
                using (var cmd = Command(_db, tx,
                    "INSERT OR IGNORE INTO runs(run_id,task_id,status,error,started_at,ended_at,has_end) " +
                    "VALUES($id,$task,$st,$err,$start,$end,$hasEnd)",
                    ("$id", record.RunId), ("$task", record.TaskId), ("$st", (int)record.Status),
                    ("$err", record.Error), ("$start", Format(record.StartedAt)),
                    ("$end", record.EndedAt is { } ended ? Format(ended) : null),
                    ("$hasEnd", ledger.HasEnd ? 1 : 0)))
                {
                    if (cmd.ExecuteNonQuery() > 0) inserted++;
                }

                foreach (var step in ledger.Steps)
                {
                    using var cmd = Command(_db, tx,
                        "INSERT OR IGNORE INTO steps(run_id,step_id,status,detail,at) VALUES($id,$step,$st,$detail,$at)",
                        ("$id", record.RunId), ("$step", step.StepId), ("$st", (int)step.Status),
                        ("$detail", step.Detail), ("$at", Format(step.At)));
                    cmd.ExecuteNonQuery();
                }
            }

            tx.Commit();
            return inserted;
        }
    }

    public string? GetMeta(string key)
    {
        lock (_gate)
        {
            using var cmd = Command(_db, null, "SELECT value FROM meta WHERE key=$k", ("$k", key));
            return cmd.ExecuteScalar() as string;
        }
    }

    public void SetMeta(string key, string value)
    {
        lock (_gate)
        {
            using var cmd = Command(_db, null,
                "INSERT INTO meta(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
                ("$k", key), ("$v", value));
            cmd.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                // 关机时把 WAL 并回主库：下次启动不必回放，也顺手把文件收干净。
                Exec(_db, "PRAGMA wal_checkpoint(TRUNCATE);");
            }
            catch (SqliteException)
            {
                // 收敛失败不影响退出：WAL 里的内容下次启动照样能回放。
            }

            _db.Dispose();
        }
    }

    private Dictionary<string, List<StepCheckpoint>> ReadStepsByRun()
    {
        var map = new Dictionary<string, List<StepCheckpoint>>(StringComparer.Ordinal);
        using var cmd = Command(_db, null, "SELECT run_id,step_id,status,detail,at FROM steps");
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var runId = reader.GetString(0);
            if (!map.TryGetValue(runId, out var list)) map[runId] = list = new List<StepCheckpoint>();
            list.Add(new StepCheckpoint(
                runId,
                reader.GetString(1),
                (TaskRunStatus)reader.GetInt32(2),
                Nullable(reader, 3),
                ParseTime(reader.GetString(4))));
        }

        return map;
    }

    /// <summary>步骤先于 run.start 到达（或 run.start 那行丢了）时的兜底行：任务名留空，续跑仍能读到步骤。</summary>
    private void EnsureRun(string runId, DateTimeOffset at)
    {
        using var cmd = Command(_db, null,
            "INSERT OR IGNORE INTO runs(run_id,task_id,status,error,started_at,ended_at,has_end) " +
            "VALUES($id,'',$st,NULL,$at,NULL,0)",
            ("$id", runId), ("$st", (int)TaskRunStatus.Running), ("$at", Format(at)));
        cmd.ExecuteNonQuery();
    }

    /// <summary>事件行只追加不消费（本批）：诊断时间线将来直接查这张表，不必再靠内存环。</summary>
    private void AppendEvent(
        SqliteTransaction tx, string kind, string runId, string? stepId, TaskRunStatus status, string? detail, DateTimeOffset at)
    {
        using var cmd = Command(_db, tx,
            "INSERT INTO events(run_id,kind,step_id,status,detail,at) VALUES($id,$kind,$step,$st,$detail,$at)",
            ("$id", runId), ("$kind", kind), ("$step", stepId), ("$st", (int)status),
            ("$detail", detail), ("$at", Format(at)));
        cmd.ExecuteNonQuery();
    }

    private void Sync(bool full) => Exec(_db, full ? "PRAGMA synchronous=FULL;" : "PRAGMA synchronous=NORMAL;");

    private static string Format(DateTimeOffset at) => at.ToString(TimeFormat, CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTime(string value)
        => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static string? Nullable(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static SqliteCommand Command(
        SqliteConnection db, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] args)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        if (tx is not null) cmd.Transaction = tx;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private static void SetMetaOn(SqliteConnection db, string key, string value)
    {
        using var cmd = Command(db, null, "INSERT OR IGNORE INTO meta(key,value) VALUES($k,$v)", ("$k", key), ("$v", value));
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
