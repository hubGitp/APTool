using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;

// 1-9 的台账探针：场景只关心“这次 run 记了哪些步、有没有收尾”，不该被存储实现绑死。
// 库在就**只读**读库（不建库、不改 schema）；`-shm` 缺失导致 ReadOnly 打不开时才退回 ReadWrite，
// 且每次读完就关连接，不做长持有。库不在才退回 runs/<runId>.jsonl。
// 断言一律吃 RunLedger 记录，不再解析 JSON 行文本。
internal static class RunLedgerProbe
{
    // WorkerHost 的 dataDirectory 是 %LOCALAPPDATA%\XingYuan\worker，库与旧台账都在它下面。
    internal static string DataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XingYuan", "worker");

    internal static string RunsDir => Path.Combine(DataDir, "runs");

    internal static string DbPath => Path.Combine(DataDir, "runs.db");

    /// <summary>上一次 <see cref="TryLoad"/> 实际读的是哪条通道：sqlite / jsonl / none。</summary>
    internal static string LastSource { get; private set; } = "none";

    /// <summary>
    /// 读一份台账；两条通道都没有就返回 false——“还没写出来”和“读不出来”都不是断言失败，
    /// 由轮询窗口兜住（与 JSONL 时代“文件还没建”同口径）。
    /// </summary>
    internal static bool TryLoad(string runId, out RunLedger ledger)
    {
        if (runId.Length == 0)
        {
            ledger = null!;
            LastSource = "none";
            return false;
        }

        if (File.Exists(DbPath) && TryLoadFromDb(runId, out ledger))
        {
            LastSource = RunLedgerKinds.Sqlite;
            return true;
        }

        if (TryLoadFromJsonl(runId, out ledger))
        {
            LastSource = RunLedgerKinds.Jsonl;
            return true;
        }

        LastSource = "none";
        return false;
    }

    /// <summary>等台账满足条件（“这次跑完了”只认本 runId 的 run.end）。超时返回最后一次读到的。</summary>
    internal static async Task<RunLedger?> WaitAsync(string runId, Func<RunLedger, bool> until, int timeoutMs)
    {
        var watch = Stopwatch.StartNew();
        RunLedger? last = null;
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            if (TryLoad(runId, out var ledger))
            {
                last = ledger;
                if (until(ledger)) return ledger;
            }

            // 500ms 而不是 120ms：这里每轮都 open/close 一条连接（Pooling=false），而 WAL 下
            // “连接数归零”会让 SQLite 尝试 checkpoint 并回收 -wal/-shm，比场景想要验的东西更吵。
            // 断言窗口本来就是秒级，放宽到 500ms 只多等两轮，换掉的是一半以上的开关抖动。
            await Task.Delay(500).ConfigureAwait(false);
        }

        return last;
    }

    /// <summary>把步骤摊成 “StepId Detail” 文本：既有断言按关键字找步，写法不用改。</summary>
    internal static string[] Render(RunLedger? ledger) => ledger is null
        ? Array.Empty<string>()
        : ledger.Steps
            .Select(s => s.Detail is { Length: > 0 } d ? $"{s.StepId} {d}" : s.StepId)
            .ToArray();

    /// <summary>终态名：口径与 JSONL 行里的 Status 一致（2/3/4 → Succeeded/Failed/Canceled）。</summary>
    internal static string StatusText(RunLedger ledger) => !ledger.HasEnd
        ? "Timeout"
        : ledger.Record.Status switch
        {
            TaskRunStatus.Succeeded => "Succeeded",
            TaskRunStatus.Failed => "Failed",
            TaskRunStatus.Canceled => "Canceled",
            _ => "Running",
        };

    /// <summary>sinceUtc 之后开始的 run（一条龙断言“两段各起了一份台账”）。</summary>
    internal static IReadOnlyList<(string RunId, string TaskId)> StartsSince(DateTime sinceUtc)
    {
        if (File.Exists(DbPath))
        {
            try
            {
                return StartsSinceDb(sinceUtc);
            }
            catch (SqliteException)
            {
                // 库被独占 / 表还没建：退回文件通道，让断言继续跑完。
            }
        }

        return StartsSinceJsonl(sinceUtc);
    }

    private static IReadOnlyList<(string RunId, string TaskId)> StartsSinceDb(DateTime sinceUtc)
    {
        var found = new List<(string, string)>();
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT run_id,task_id,started_at FROM runs";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            // 时间在 C# 里比：started_at 是带偏移的 ISO 文本，字符串比在跨时区时会错序。
            if (Parse(reader.GetString(2)).UtcDateTime >= sinceUtc) found.Add((reader.GetString(0), reader.GetString(1)));
        }

        return found;
    }

    private static IReadOnlyList<(string RunId, string TaskId)> StartsSinceJsonl(DateTime sinceUtc)
    {
        var found = new List<(string, string)>();
        if (!Directory.Exists(RunsDir)) return found;
        foreach (var path in Directory.GetFiles(RunsDir, "*.jsonl"))
        {
            if (File.GetLastWriteTimeUtc(path) < sinceUtc) continue;
            var ledger = ReadJsonl(path, Path.GetFileNameWithoutExtension(path));
            if (ledger is not null) found.Add((ledger.Record.RunId, ledger.Record.TaskId));
        }

        return found;
    }

    private static bool TryLoadFromDb(string runId, out RunLedger ledger)
    {
        ledger = null!;
        try
        {
            using var db = Open();
            RunRecord? record = null;
            var hasEnd = false;
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT task_id,status,error,started_at,ended_at,has_end FROM runs WHERE run_id=$id";
                cmd.Parameters.AddWithValue("$id", runId);
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    hasEnd = reader.GetInt32(5) != 0;
                    record = new RunRecord(
                        reader.GetString(0),
                        runId,
                        hasEnd ? (TaskRunStatus)reader.GetInt32(1) : TaskRunStatus.Canceled,
                        reader.IsDBNull(2) ? (hasEnd ? null : "interrupted") : reader.GetString(2),
                        Parse(reader.GetString(3)),
                        reader.IsDBNull(4) ? null : Parse(reader.GetString(4)));
                }
            }

            var steps = new List<StepCheckpoint>();
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT step_id,status,detail,at FROM steps WHERE run_id=$id ORDER BY at, rowid";
                cmd.Parameters.AddWithValue("$id", runId);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    steps.Add(new StepCheckpoint(
                        runId,
                        reader.GetString(0),
                        (TaskRunStatus)reader.GetInt32(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2),
                        Parse(reader.GetString(3))));
                }
            }

            if (record is null && steps.Count == 0) return false;
            // 步骤先到、run.start 那行还没提交：按“在跑”处理，别把半截台账当已收尾。
            record ??= new RunRecord(string.Empty, runId, TaskRunStatus.Running, null, steps[0].At, null);
            ledger = new RunLedger(record, steps, hasEnd);
            return true;
        }
        catch (SqliteException)
        {
            return false; // 库被别人独占 / 表还没建：等下一轮
        }
    }

    private static bool TryLoadFromJsonl(string runId, out RunLedger ledger)
    {
        ledger = null!;
        var path = Path.Combine(RunsDir, runId + ".jsonl");
        if (!File.Exists(path)) return false;
        var built = ReadJsonl(path, runId);
        if (built is null) return false;
        ledger = built;
        return true;
    }

    private static RunLedger? ReadJsonl(string path, string fallbackRunId)
    {
        try
        {
            if (!JsonlLedgerReader.TryReadEvents(path, out var events, out var tooLarge, out _) || tooLarge || events.Count == 0)
            {
                return null;
            }

            return JsonlLedgerReader.BuildLedger(fallbackRunId, events, Array.Empty<StepCheckpoint>(), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // 边写边读撞共享冲突：当“还没写”，由重试窗口兜住
        }
    }

    /// <summary>
    /// 探针连接：优先 <see cref="SqliteOpenMode.ReadOnly"/>——Worker 正在写的时候，探针**绝不**能成为
    /// 最后一个连接（WAL 模式下最后一个连接关闭会 checkpoint 并删掉 <c>-wal</c>/<c>-shm</c>，等于把
    /// 崩溃现场抹掉）。ReadOnly 在 <c>-shm</c> 缺失（Worker 没在跑、WAL 已收干净）时会打不开，
    /// 这时才退回 ReadWrite，且只跑 SELECT。
    /// </summary>
    private static SqliteConnection Open()
    {
        try
        {
            return Connect(SqliteOpenMode.ReadOnly);
        }
        catch (SqliteException)
        {
            return Connect(SqliteOpenMode.ReadWrite);
        }
    }

    private static SqliteConnection Connect(SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Mode = mode,
            Pooling = false,
            DefaultTimeout = 5,
        }.ToString());
        db.Open();
        return db;
    }

    private static DateTimeOffset Parse(string value)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? at
            : DateTimeOffset.MinValue;
}
