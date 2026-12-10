using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using XingYuan.Core.Logging;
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
public sealed partial class SqliteRunStore : IRunLedgerStore
{
    /// <summary>时间统一 ISO-8601 带偏移往返：本地时区漂移不该改变步骤顺序。</summary>
    private const string TimeFormat = "O";

    private readonly object _gate = new();
    private readonly SqliteConnection _db;
    private readonly HashSet<string> _strict = new(StringComparer.Ordinal);
    private readonly AgentLog? _log;
    private bool _disposed;
    private bool _readDegraded;

    private SqliteRunStore(SqliteConnection db, string path, AgentLog? log)
    {
        _db = db;
        _log = log;
        Info = new RunStoreInfo(RunLedgerKinds.Sqlite, path);
    }

    /// <summary>
    /// 存储自述。<c>Fallback</c> 正常为空；读路径撞上损坏/结构不符时会就地补上原因——
    /// 后台库坏掉不会让进程重启，不标出来就等于「状态卡一直在、但永远说不出话」。
    /// </summary>
    public RunStoreInfo Info { get; private set; }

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
                // 但同时必须把上一次的收尾结论作废：只重置 status 会留下一行 has_end=1 + Running，
                // 那会被读成「已结束但还在跑」，续跑判据（HasEnd && Succeeded）也跟着读错。
                "ON CONFLICT(run_id) DO UPDATE SET task_id=excluded.task_id, status=excluded.status, " +
                "has_end=0, ended_at=NULL, error=NULL;",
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
            using var tx = _db.BeginTransaction();
            EnsureRun(tx, runId, at);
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

    public void ClearStrictFsync(string runId)
    {
        lock (_gate)
        {
            if (!_strict.Remove(runId)) return;
            if (_strict.Count == 0) Sync(false);
        }
    }

    /// <summary>还挂在逐条提交档位上的 run 数。<c>PRAGMA synchronous</c> 是连接级设置：只要还剩一个，全局都在 fsync。</summary>
    public int ActiveStrictRuns
    {
        get
        {
            lock (_gate) return _strict.Count;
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
                            TimeOrMin(reader.GetString(3)),
                            TimeOrNull(Nullable(reader, 4)));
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
                            TimeOrMin(reader.GetString(3))));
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
            catch (Exception ex) when (ex is SqliteException or FormatException or InvalidCastException or OverflowException)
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
            try
            {
                return QueryRecentRuns(max);
            }
            catch (SqliteException ex)
            {
                // 这一处挂在 QueryState 上、每秒被看门狗问一次：抛出去就是状态卡 /「继续上次」/ 链进度
                // 一起哑，而进程还活着——最难受的失败形态。读不出来就返回空列表并把原因挂到存储自述，
                // 让降级在 state.storageFallback 里看得见（与不变式 20「降级必须留痕」同口径）。
                NoteReadFailure("recent-runs-unreadable", ex);
                return Array.Empty<RunSummary>();
            }
        }
    }
    /// <summary>
    /// 最近 <paramref name="limit"/> 条事件（最旧 → 最新），给诊断时间线用。
    /// 必须带 LIMIT：<c>events</c> 还没有裁剪策略，它的体量只随挂机时长涨。
    /// 读不出来返回空表并留痕，绝不抛——这条路径挂在「导出诊断包」上。
    /// </summary>
    public IReadOnlyList<JsonlRunStore.RunEvent> ReadRecentEvents(int limit)
    {
        if (limit <= 0) return Array.Empty<JsonlRunStore.RunEvent>();
        lock (_gate)
        {
            try
            {
                var rows = new List<JsonlRunStore.RunEvent>(limit);
                using var cmd = Command(_db, null,
                    "SELECT run_id,kind,step_id,status,detail,at FROM events ORDER BY id DESC LIMIT $n",
                    ("$n", limit));
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        rows.Add(new JsonlRunStore.RunEvent(
                            reader.GetString(1), Nullable(reader, 2) ?? string.Empty, reader.GetString(0),
                            reader.IsDBNull(3) ? TaskRunStatus.Canceled : (TaskRunStatus)reader.GetInt64(3),
                            Nullable(reader, 4))
                        {
                            At = Nullable(reader, 5) is { } at ? TimeOrMin(at) : DateTimeOffset.MinValue,
                        });
                    }
                }

                rows.Reverse(); // SQL 按 id 倒序取，回给调用方要按时间正序
                return rows;
            }
            catch (Exception ex) when (ex is SqliteException or InvalidCastException or FormatException or OverflowException)
            {
                NoteReadFailure("timeline-unreadable", ex);
                return Array.Empty<JsonlRunStore.RunEvent>();
            }
        }
    }

    /// <summary>
    /// 「继续上次」的真实查询。QueryState 每秒问一次，这里只允许「走索引取几行就停」：
    /// 总步数会随历史线性涨到几十万行，对 steps 全表聚合等于把探活预算吃光。
    ///
    /// 过滤全部下推成 SQL，不再「先取一个候选窗口再在内存里筛」——旧写法有两个漏洞：
    /// 1) 连续 20 条零成功步的拒绝类运行（另一个任务正在跑 / input-busy）会把窗口占满，
    ///    更早那条真能续的运行因此永远轮不到；
    /// 2) 已正常跑完的运行白占配额（最近 5 次都跑完 = 列表空，第 6 条可续的看不见）。
    /// 现在一次索引扫描到够数就停（`steps_status` 覆盖 EXISTS / COUNT），已成功收尾的运行与
    /// 零成功步的运行都不出现。
    /// </summary>
    private List<RunSummary> QueryRecentRuns(int max)
    {
        var list = new List<RunSummary>(max);
        using var cmd = Command(_db, null,
            "SELECT r.run_id,r.task_id,r.status,r.error,r.started_at,r.ended_at,r.has_end," +
            "  (SELECT COUNT(*) FROM steps s WHERE s.run_id=r.run_id AND s.status=$ok) AS done " +
            "FROM runs r " +
            "WHERE (r.has_end=0 OR r.status<>$ok) " +
            "  AND EXISTS(SELECT 1 FROM steps s WHERE s.run_id=r.run_id AND s.status=$ok) " +
            "ORDER BY r.started_at DESC LIMIT $max",
            ("$ok", (int)TaskRunStatus.Succeeded), ("$max", max));
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                var runId = reader.GetString(0);
                var hasEnd = reader.GetInt32(6) != 0;
                list.Add(new RunSummary(
                    new RunRecord(
                        reader.GetString(1),
                        runId,
                        // 没有 run.end 就是上一进程没收尾：一律「中断且可续」，与 JSONL 回读同口径。
                        hasEnd ? (TaskRunStatus)reader.GetInt32(2) : TaskRunStatus.Canceled,
                        hasEnd ? Nullable(reader, 3) : "interrupted",
                        // 手改库 / 外部工具写进来的时间戳可能不是 "O" 格式：按 MinValue 兜底，
                        // 绝不在这里抛 —— 这一处挂在 QueryState 上，抛一次就是状态卡整条哑掉。
                        TimeOrMin(reader.GetString(4)),
                        TimeOrNull(Nullable(reader, 5))),
                    reader.GetInt32(7),
                    hasEnd));
            }
        }

        return list;
    }

    /// <summary>
    /// 读路径撞上坏库时就地标记降级：只留第一条，避免每秒一次把日志刷满。
    /// 自述进 <see cref="RunStoreInfo.Fallback"/>，随 <c>StateSnapshot</c> 一起出现在
    /// <c>QueryState.storageFallback</c>——降级不许静默。
    /// </summary>
    private void NoteReadFailure(string reason, Exception ex)
    {
        if (_readDegraded) return;
        _readDegraded = true;
        Info = Info with { Fallback = reason };
        _log?.Warn($"run store: sqlite 读失败（{reason}）：{ex.Message}；此后按空结果返回，状态里会带 storageFallback");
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

    /// <summary>步骤先于 run.start 到达（或 run.start 那行丢了）时的兜底行：任务名留空，续跑仍能读到步骤。</summary>
    private void EnsureRun(SqliteTransaction tx, string runId, DateTimeOffset at)
    {
        using var cmd = Command(_db, tx,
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

    /// <summary>
    /// 读时间戳，读不懂就按“不知道”处理：库里这一列在正常写入路径上恒为 <c>"O"</c>，
    /// 能读坏只可能是手改库 / 外部工具写入 / 将来迁移写错格式。两条读路径都走这里，口径不许分叉。
    /// </summary>
    private static bool TryParseTime(string value, out DateTimeOffset at)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out at);

    /// <summary>读不懂就取 <see cref="DateTimeOffset.MinValue"/>：排序难看无所谓，抛异常会连带整条读路径。</summary>
    private static DateTimeOffset TimeOrMin(string value) => TryParseTime(value, out var at) ? at : DateTimeOffset.MinValue;

    /// <summary>可空时间列：读不懂就是“没有收尾时间”。</summary>
    private static DateTimeOffset? TimeOrNull(string? value)
        => value is not null && TryParseTime(value, out var at) ? at : null;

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
}
