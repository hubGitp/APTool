using System.Diagnostics;
using System.Text.Json;
using XingYuan.Core.Tasks;

namespace XingYuan.Core.Storage;

/// <summary>
/// 运行态落盘接口。Phase 0 用 JSONL（零依赖、可直接读、崩溃不丢已写行）；
/// 1-9 起默认走 SQLite(WAL)，两条实现共用本接口，调用方不用改。
/// </summary>
public interface IRunStore
{
    void RunStarted(string taskId, string runId);
    void Step(string runId, string stepId, TaskRunStatus status, string? detail = null);
    void RunFinished(string runId, TaskRunStatus status, string? error = null);
    IReadOnlyList<StepCheckpoint> LoadCheckpoints(string runId);
}

/// <summary>
/// 只读侧契约：续跑计划（<see cref="TryLoadLedger"/>）、「继续上次」列表（<see cref="RecentRuns"/>）、
/// 启动回放（<see cref="RebuildFromDisk"/>）与不可逆任务需要的逐条提交（<see cref="SetStrictFsync"/>）。
///
/// 1-9 之前这四个成员挂在具体类型 <see cref="JsonlRunStore"/> 上，宿主与状态快照只能引用具体类型，
/// 换存储实现就得改四处接线。抽成接口后 <c>TaskLauncher</c> / <c>StateSnapshot</c> /
/// <c>LaunchStep</c> / <c>WorkerHost</c> 只认接口，实现可以整体替换。
/// </summary>
public interface IRunLedgerStore : IRunStore, IDisposable
{
    /// <summary>存储自述：实现名、位置、降级原因。降级必须能被外部看见，不许静默。</summary>
    RunStoreInfo Info { get; }

    /// <summary>把该 run 切到逐条提交：进程被杀也不丢已写步骤（不可逆步骤的任务必须开）。</summary>
    void SetStrictFsync(string runId);

    /// <summary>
    /// 解除 <see cref="SetStrictFsync"/>。正常收尾由 <c>RunFinished</c> 自动解除；
    /// 任务在写第一行之前就被拒（另一个任务正在跑 / 输入被占）走不到 RunFinished，
    /// 必须显式放开，否则后续所有提交都被钉在逐条 fsync 上（写放大）。
    /// </summary>
    void ClearStrictFsync(string runId);

    /// <summary>
    /// 还挂在逐条提交档位上的 run 数。<c>0</c> 是常态：大于 0 说明某个 run 开了 strict 却没人放开，
    /// 整个进程（PRAGMA synchronous 是连接级设置）都会跟着 fsync——任务明显变慢，且没有任何信号。
    /// 门禁靠它看住「开了就要放」，也让性能测量能确认自己跑在常态档位上。
    /// </summary>
    int ActiveStrictRuns { get; }

    /// <summary>
    /// 读一次运行的全部事实。<paramref name="reason"/> 为 <c>ledger-unreadable</c> 时不得截断使用——
    /// 宁可不续，不可少跑。
    /// </summary>
    bool TryLoadLedger(string runId, out RunLedger ledger, out string? reason);

    /// <summary>
    /// 最近几条可续运行：已完成至少一步、按开始时间倒序。
    /// 「已正常跑完（<c>HasEnd</c> 且成功）」的不算可续，不该占配额——否则最近几次都跑完时列表就是空的，
    /// 更早那条真能续的运行永远轮不到。两种实现共用这条口径。
    /// </summary>
    IReadOnlyList<RunSummary> RecentRuns(int max = 5);

    /// <summary>
    /// 最近 <paramref name="limit"/> 条运行事件（最旧 → 最新），给诊断时间线用。
    /// 这条路径挂在「导出诊断包」上：读不出来一律返回空表 + 留痕，绝不抛；
    /// 调用方拿不到就退回内存步骤环（<c>DiagnosticsCollector</c>），包照样能导出来。
    ///
    /// 两条实现的覆盖范围**不完全一致**，这里是如实记录而不是待修的 bug：
    /// SQLite 读全库最后 <paramref name="limit"/> 条（WAL 提交即事实）；
    /// JSONL 只看最近 8 份台账，且只能看到已 flush 的行（32 行一批的写缓冲，
    /// 正在写的那一段可能还没落地），单份超 8MB 的台账整份跳过。
    /// </summary>
    IReadOnlyList<JsonlRunStore.RunEvent> ReadRecentEvents(int limit);

    /// <summary>启动回放：把磁盘上已有的事实装回内存摘要。</summary>
    RebuildReport RebuildFromDisk(int maxFiles = 50);
}

/// <summary>
/// 存储自述。<c>Fallback</c> 为空表示正常；非空表示“首选存储不可用、已回退到兼容通道”，
/// 原因进日志与状态快照（库损坏、原生库缺失都走这条，禁止静默重置台账）。
/// </summary>
public sealed record RunStoreInfo(string Kind, string Location, string? Fallback = null)
{
    public bool Degraded => Fallback is { Length: > 0 };

    public string Describe() => Degraded ? $"{Kind} ({Location}) fallback={Fallback}" : $"{Kind} ({Location})";
}

public sealed record StepCheckpoint(string RunId, string StepId, TaskRunStatus Status, string? Detail, DateTimeOffset At);

public sealed record RunRecord(string TaskId, string RunId, TaskRunStatus Status, string? Error, DateTimeOffset StartedAt, DateTimeOffset? EndedAt);

/// <summary>
/// 一条可续运行的摘要：复用现成的 <see cref="RunRecord"/>，另带已完成步数与是否正常收尾。
/// <c>HasEnd=false</c> 的（崩溃 / 被看门狗杀 / 用户关窗口）才是最该续的一批，必须能出现在列表里。
/// </summary>
public sealed record RunSummary(RunRecord Run, int DoneSteps, bool HasEnd);

/// <summary>
/// 一次运行从磁盘回放出来的全部事实。检查点以磁盘为准：内存里那份只是写入缓冲的镜像。
/// </summary>
public sealed record RunLedger(RunRecord Record, IReadOnlyList<StepCheckpoint> Steps, bool HasEnd)
{
    /// <summary>已成功完成的去重步数（`skipped(completed)` 也算完成，续跑要能跳过它）。</summary>
    public int DoneSteps => Steps.Count(s => s.Status == TaskRunStatus.Succeeded);
}

/// <summary>启动回放的耗时与异常计数，交给宿主决定打 INFO 还是 WARN。</summary>
public sealed record RebuildReport(int Files, int Runs, int BadLines, long ElapsedMs)
{
    /// <summary>回放超过这个耗时就升级成 WARN（正常应 &lt;150ms，1-9 换 SQLite 后自然更快）。</summary>
    public const int SlowMs = 300;

    public bool Slow => ElapsedMs >= SlowMs;

    public string Describe() => $"run ledger rebuilt: files={Files} runs={Runs} bad={BadLines} in {ElapsedMs}ms";
}

/// <summary>
/// 追加式运行台账：每行一条 JSON，写入用 FileStream + Flush，进程被杀也只丢最后一行。
/// 1-9 起它是兼容与回退通道（<c>--store=jsonl</c>），也是 SQLite 库的一次性导入源。
/// </summary>
public sealed class JsonlRunStore : IRunLedgerStore
{
    /// <summary>单个台账的上限：超过就判“不可续”，绝不截断头部（截断会让早期步骤重跑）。</summary>
    public const int MaxLedgerLines = JsonlLedgerReader.MaxLedgerLines;

    public const long MaxLedgerBytes = JsonlLedgerReader.MaxLedgerBytes;

    private readonly object _gate = new();
    private readonly string _directory;
    private readonly Dictionary<string, List<StepCheckpoint>> _checkpoints = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _doneStepIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RunSummary> _summaries = new(StringComparer.Ordinal);

    // 每个 run 复用一个流：之前每一步都 open/close + Flush(true)（fsync），
    // 一条龙任务每秒几十步会把磁盘拖成瓶颈（评审 P1-7）。
    private readonly Dictionary<string, RunWriter> _writers = new(StringComparer.Ordinal);

    // 不可逆步骤的任务逐条 fsync：批量写时进程被杀最多丢 31 条步骤行，而“卖错东西”重放一次就是事故。
    private readonly HashSet<string> _strictFsync = new(StringComparer.Ordinal);

    /// <param name="fallback">非空表示“首选存储不可用、已回退到这里”，原因原样进状态快照。</param>
    public JsonlRunStore(string directory, string? fallback = null)
    {
        _directory = directory;
        Directory.CreateDirectory(directory);
        Info = new RunStoreInfo(RunLedgerKinds.Jsonl, directory, fallback);
    }

    public RunStoreInfo Info { get; }

    /// <summary>回放时跳过的坏行数（崩溃时最后一行常是半截）。</summary>
    public int BadLines { get; private set; }

    public string RunFile(string runId) => Path.Combine(_directory, $"{Sanitize(runId)}.jsonl");

    public void RunStarted(string taskId, string runId)
    {
        lock (_gate)
        {
            _summaries[runId] = new RunSummary(
                new RunRecord(taskId, runId, TaskRunStatus.Running, null, DateTimeOffset.Now, null), 0, false);
        }

        // taskId 只在这一行里：step / run.end 行的 StepId 分别是步骤 id 与空串，回放时不能拿来兜底。
        Append(runId, new RunEvent("run.start", taskId, runId, TaskRunStatus.Running, null) { TaskId = taskId });
    }

    public void Step(string runId, string stepId, TaskRunStatus status, string? detail = null)
    {
        var checkpoint = new StepCheckpoint(runId, stepId, status, detail, DateTimeOffset.Now);
        lock (_gate)
        {
            if (!_checkpoints.TryGetValue(runId, out var list))
            {
                _checkpoints[runId] = list = new List<StepCheckpoint>();
            }

            // 检查点以磁盘为准（LoadCheckpoints 会回读文件），内存这份不再裁头：
            // 裁头会让超过 200 步的运行只续到最近 200 步，前面全当没跑过（1-3 方案 §2.1）。
            list.Add(checkpoint);

            if (!_doneStepIds.TryGetValue(runId, out var done))
            {
                _doneStepIds[runId] = done = new HashSet<string>(StringComparer.Ordinal);
            }

            if (status == TaskRunStatus.Succeeded && done.Add(stepId)
                && _summaries.TryGetValue(runId, out var summary))
            {
                _summaries[runId] = summary with { DoneSteps = done.Count };
            }
        }

        Append(runId, new RunEvent("step", stepId, runId, status, detail));
    }

    public void RunFinished(string runId, TaskRunStatus status, string? error = null)
    {
        lock (_gate)
        {
            if (_summaries.TryGetValue(runId, out var summary))
            {
                _summaries[runId] = new RunSummary(
                    summary.Run with { Status = status, Error = error, EndedAt = DateTimeOffset.Now },
                    summary.DoneSteps,
                    true);
            }
        }

        Append(runId, new RunEvent("run.end", string.Empty, runId, status, error));
        // run 结束就收盘：文件句柄不跨任务堆着，也顺便把最后几行 fsync 落稳。
        // 一条龙把单会话的 run 数放大 5–20 倍，靠进程退出 Dispose 会让句柄一直堆着。
        lock (_gate)
        {
            // strict 档位也跟着收尾一起放开（与 SqliteRunStore 同口径）：留着它，同一 runId 再开一次
            // 之后每行都在 fsync，而且没有任何信号。
            _strictFsync.Remove(runId);
            if (_writers.Remove(runId, out var writer)) writer.Dispose();
        }
    }

    public void SetStrictFsync(string runId)
    {
        lock (_gate)
        {
            _strictFsync.Add(runId);
            if (_writers.TryGetValue(runId, out var writer)) writer.Strict = true;
        }
    }

    public void ClearStrictFsync(string runId)
    {
        lock (_gate)
        {
            _strictFsync.Remove(runId);
            if (_writers.TryGetValue(runId, out var writer)) writer.Strict = false;
        }
    }

    /// <summary>诊断时间线最多读几个台账文件：条数由 <c>limit</c> 兜住，这里只防「1558 份全扫」。</summary>
    private const int MaxTimelineFiles = 8;

    /// <summary>
    /// 最近 <paramref name="limit"/> 条事件（最旧 → 最新），给诊断时间线用。
    /// 只看最近几个台账文件：把 1558 份历史全扫一遍会让一次「导出诊断包」变成几秒的卡顿，
    /// 而时间线要回答的只是「刚才那一段发生了什么」。
    /// </summary>
    public IReadOnlyList<RunEvent> ReadRecentEvents(int limit)
    {
        if (limit <= 0) return Array.Empty<RunEvent>();

        var tail = new List<RunEvent>();
        try
        {
            var files = new DirectoryInfo(_directory).GetFiles("*.jsonl")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(MaxTimelineFiles);
            foreach (var file in files)
            {
                if (!JsonlLedgerReader.TryReadTailEvents(file.FullName, limit, out var events, out _)) continue;
                tail.InsertRange(0, events); // 文件由新到旧遍历，插到前面保持整体正序
                if (tail.Count >= limit) break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 台账目录读不动不是致命错误：诊断包少了时间线而已，别把导出整条打挂。
            return Array.Empty<RunEvent>();
        }

        return tail.Count <= limit ? tail : tail.GetRange(tail.Count - limit, limit);
    }
    public int ActiveStrictRuns
    {
        get
        {
            lock (_gate) return _strictFsync.Count;
        }
    }

    /// <summary>磁盘全量 ∪ 内存增量，按 stepId 去重。超上限时返回空列表，原因由 <see cref="TryLoadLedger"/> 给出。</summary>
    public IReadOnlyList<StepCheckpoint> LoadCheckpoints(string runId)
        => TryLoadLedger(runId, out var ledger, out _) ? ledger.Steps : Array.Empty<StepCheckpoint>();

    public bool TryLoadLedger(string runId, out RunLedger ledger, out string? reason)
    {
        ledger = null!;
        reason = null;

        StepCheckpoint[] memory;
        RunSummary? known;
        lock (_gate)
        {
            memory = _checkpoints.TryGetValue(runId, out var list) ? list.ToArray() : Array.Empty<StepCheckpoint>();
            known = _summaries.TryGetValue(runId, out var summary) ? summary : null;
        }

        var events = new List<RunEvent>();
        var path = RunFile(runId);
        if (File.Exists(path))
        {
            if (!JsonlLedgerReader.TryReadEvents(path, out events, out var tooLarge, out _))
            {
                reason = "ledger-unreadable";
                return false;
            }

            if (tooLarge)
            {
                reason = "ledger-too-large";
                return false;
            }
        }

        if (events.Count == 0 && memory.Length == 0 && known is null)
        {
            reason = "not-found";
            return false;
        }

        ledger = JsonlLedgerReader.BuildLedger(runId, events, memory, known);
        return true;
    }

    public IReadOnlyList<RunSummary> RecentRuns(int max = 5)
    {
        if (max <= 0) return Array.Empty<RunSummary>();
        lock (_gate)
        {
            return _summaries.Values
                .Where(s => s.DoneSteps > 0 && !(s.HasEnd && s.Run.Status == TaskRunStatus.Succeeded))
                .OrderByDescending(s => s.Run.StartedAt)
                .Take(max)
                .ToArray();
        }
    }

    /// <summary>
    /// 启动时回放最近若干台账，供「继续上次」列表与断裂运行判定用。
    /// runId 一律取行内 <c>RunId</c>：文件名是 <see cref="Sanitize"/> 的有损变换，反推会读错。
    /// </summary>
    public RebuildReport RebuildFromDisk(int maxFiles = 50)
    {
        var watch = Stopwatch.StartNew();
        string[] files;
        try
        {
            files = Directory.GetFiles(_directory, "*.jsonl");
        }
        catch (IOException)
        {
            return new RebuildReport(0, 0, 0, 0);
        }

        var picked = files
            .Select(f => new FileInfo(f))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Take(Math.Max(1, maxFiles))
            .ToArray();

        var runs = 0;
        var bad = 0;
        lock (_gate)
        {
            foreach (var file in picked)
            {
                if (!JsonlLedgerReader.TryReadEvents(file.FullName, out var events, out var tooLarge, out var badLines))
                {
                    continue;
                }

                bad += badLines;
                if (tooLarge || events.Count == 0) continue;

                var ledger = JsonlLedgerReader.BuildLedger(string.Empty, events, Array.Empty<StepCheckpoint>(), null);
                if (ledger.Record.RunId.Length == 0 || ledger.Record.TaskId.Length == 0) continue;
                _summaries[ledger.Record.RunId] = new RunSummary(ledger.Record, ledger.DoneSteps, ledger.HasEnd);
                runs++;
            }
        }

        BadLines = bad;
        watch.Stop();
        return new RebuildReport(picked.Length, runs, bad, watch.ElapsedMilliseconds);
    }

    private void Append(string runId, RunEvent evt)
    {
        var line = JsonSerializer.Serialize(evt, JsonlLedgerReader.JsonOptions) + Environment.NewLine;
        lock (_gate)
        {
            if (!_writers.TryGetValue(runId, out var writer))
            {
                _writers[runId] = writer = new RunWriter(RunFile(runId)) { Strict = _strictFsync.Contains(runId) };
            }

            writer.WriteLine(line, forceFsync: evt.Kind == "run.end");
        }
    }

    /// <summary>单个 run 的追加写入器：缓冲写 + 每 N 行一次 fsync（Strict 时逐行）。</summary>
    private sealed class RunWriter : IDisposable
    {
        private readonly FileStream _stream;
        private readonly StreamWriter _writer;
        private int _pending;

        public RunWriter(string path)
        {
            _stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 8192);
            _writer = new StreamWriter(_stream) { AutoFlush = false };
        }

        /// <summary>不可逆步骤的任务打开：每行都落到盘上，进程被杀也不重放已完成的步骤。</summary>
        public bool Strict { get; set; }

        public void WriteLine(string line, bool forceFsync)
        {
            _writer.Write(line);
            // NewLine 之后内核缓冲已拿到数据；fsync 只是保证掉电不丢，按批次做。
            if (forceFsync || Strict || ++_pending >= FsyncEveryLines)
            {
                _writer.Flush();
                _stream.Flush(true);
                _pending = 0;
            }
        }

        public void Dispose()
        {
            _writer.Flush();
            _stream.Flush(true);
            _writer.Dispose();
            _stream.Dispose();
        }
    }

    private const int FsyncEveryLines = 32;

    private static string Sanitize(string value) =>
        string.Join("_", value.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var writer in _writers.Values) writer.Dispose();
            _writers.Clear();
        }
    }

    public sealed record RunEvent(string Kind, string StepId, string RunId, TaskRunStatus Status, string? Detail)
    {
        public DateTimeOffset At { get; init; } = DateTimeOffset.Now;

        /// <summary>任务名。只对 <c>run.start</c> 行填：其它行的 StepId 会被误当任务名。</summary>
        public string? TaskId { get; init; }
    }
}

/// <summary>`--store` 认的两种实现名。拼错时必须回落到默认并留日志，不能静默当成默认。</summary>
public static class RunLedgerKinds
{
    public const string Sqlite = "sqlite";

    public const string Jsonl = "jsonl";

    public const string Default = Sqlite;

    /// <summary>把命令行取值规整成实现名；认不出来时返回 <c>null</c> 交给调用方决定并告警。</summary>
    public static string? Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Sqlite => Sqlite,
        Jsonl => Jsonl,
        _ => null,
    };
}
