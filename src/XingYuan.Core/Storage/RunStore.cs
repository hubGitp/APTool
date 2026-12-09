using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using XingYuan.Core.Tasks;

namespace XingYuan.Core.Storage;

/// <summary>
/// 运行态落盘接口。Phase 0 用 JSONL（零依赖、可直接读、崩溃不丢已写行）；
/// Phase 1 接入 SQLite(WAL) 后实现同一个接口，调用方不用改。
/// </summary>
public interface IRunStore
{
    void RunStarted(string taskId, string runId);
    void Step(string runId, string stepId, TaskRunStatus status, string? detail = null);
    void RunFinished(string runId, TaskRunStatus status, string? error = null);
    IReadOnlyList<StepCheckpoint> LoadCheckpoints(string runId);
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
/// </summary>
public sealed class JsonlRunStore : IRunStore, IDisposable
{
    /// <summary>单个台账的上限：超过就判“不可续”，绝不截断头部（截断会让早期步骤重跑）。</summary>
    public const int MaxLedgerLines = 200_000;

    public const long MaxLedgerBytes = 8L * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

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

    public JsonlRunStore(string directory)
    {
        _directory = directory;
        Directory.CreateDirectory(directory);
    }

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
            if (_writers.Remove(runId, out var writer)) writer.Dispose();
        }
    }

    /// <summary>把该 run 切到逐条 fsync：进程被杀也不丢已写的步骤行（不可逆步骤的任务必须开）。</summary>
    public void SetStrictFsync(string runId)
    {
        lock (_gate)
        {
            _strictFsync.Add(runId);
            if (_writers.TryGetValue(runId, out var writer)) writer.Strict = true;
        }
    }

    /// <summary>磁盘全量 ∪ 内存增量，按 stepId 去重。超上限时返回空列表，原因由 <see cref="TryLoadLedger"/> 给出。</summary>
    public IReadOnlyList<StepCheckpoint> LoadCheckpoints(string runId)
        => TryLoadLedger(runId, out var ledger, out _) ? ledger.Steps : Array.Empty<StepCheckpoint>();

    /// <summary>
    /// 读一次运行的全部事实。<paramref name="reason"/> 为 <c>ledger-too-large</c> 时不得截断使用——
    /// 宁可不续，不可少跑。
    /// </summary>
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
            if (!TryReadEvents(path, out events, out var tooLarge, out _))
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

        ledger = BuildLedger(runId, events, memory, known);
        return true;
    }

    /// <summary>最近几条可续运行：已完成至少一步、按开始时间倒序。零步骤的拒绝类台账不进列表。</summary>
    public IReadOnlyList<RunSummary> RecentRuns(int max = 5)
    {
        if (max <= 0) return Array.Empty<RunSummary>();
        lock (_gate)
        {
            return _summaries.Values
                .Where(s => s.DoneSteps > 0)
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
                if (!TryReadEvents(file.FullName, out var events, out var tooLarge, out var badLines))
                {
                    continue;
                }

                bad += badLines;
                if (tooLarge || events.Count == 0) continue;

                var ledger = BuildLedger(string.Empty, events, Array.Empty<StepCheckpoint>(), null);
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
        var line = JsonSerializer.Serialize(evt, JsonOptions) + Environment.NewLine;
        lock (_gate)
        {
            if (!_writers.TryGetValue(runId, out var writer))
            {
                _writers[runId] = writer = new RunWriter(RunFile(runId)) { Strict = _strictFsync.Contains(runId) };
            }

            writer.WriteLine(line, forceFsync: evt.Kind == "run.end");
        }
    }

    private static RunLedger BuildLedger(
        string fallbackRunId,
        List<RunEvent> events,
        StepCheckpoint[] memory,
        RunSummary? known)
    {
        var runId = fallbackRunId;
        var taskId = known?.Run.TaskId ?? string.Empty;
        var startedAt = known?.Run.StartedAt ?? default;
        TaskRunStatus? endStatus = null;
        string? endDetail = null;
        DateTimeOffset? endedAt = null;

        var steps = new Dictionary<string, StepCheckpoint>(StringComparer.Ordinal);
        void Put(StepCheckpoint checkpoint)
        {
            // 同一 stepId 以最后一条为准：重试会先写 Running 再写 Succeeded。
            steps[checkpoint.StepId] = checkpoint;
        }

        foreach (var evt in events)
        {
            if (runId.Length == 0) runId = evt.RunId;
            switch (evt.Kind)
            {
                case "run.start":
                    // 旧台账没有 taskId 键，落的是 StepId（当时借用它带任务名）；新行只认 TaskId。
                    if (evt.TaskId is { Length: > 0 } declared) taskId = declared;
                    else if (taskId.Length == 0) taskId = evt.StepId;
                    if (startedAt == default) startedAt = evt.At;
                    break;
                case "step":
                    Put(new StepCheckpoint(runId, evt.StepId, evt.Status, evt.Detail, evt.At));
                    break;
                case "run.end":
                    endStatus = evt.Status;
                    endDetail = evt.Detail;
                    endedAt = evt.At;
                    break;
            }
        }

        // 内存增量覆盖文件：写入是按批 flush 的，最后几条步骤还在缓冲里。
        foreach (var checkpoint in memory) Put(checkpoint);

        var ordered = steps.Values.OrderBy(s => s.At).ToArray();
        if (startedAt == default) startedAt = ordered.Length > 0 ? ordered[0].At : DateTimeOffset.MinValue;

        // 没有 run.end 说明上一进程没正常收尾（崩溃 / 被杀 / 关窗口）：一律按“中断且可续”处理。
        var hasEnd = endStatus is not null;
        var record = new RunRecord(
            taskId,
            runId,
            hasEnd ? endStatus!.Value : TaskRunStatus.Canceled,
            hasEnd ? endDetail : "interrupted",
            startedAt,
            endedAt);

        return new RunLedger(record, ordered, hasEnd);
    }

    private static bool TryReadEvents(string path, out List<RunEvent> events, out bool tooLarge, out int badLines)
    {
        events = new List<RunEvent>();
        tooLarge = false;
        badLines = 0;

        try
        {
            if (new FileInfo(path).Length > MaxLedgerBytes)
            {
                tooLarge = true;
                return false;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (line.Length == 0) continue;
                if (events.Count >= MaxLedgerLines)
                {
                    tooLarge = true;
                    return false;
                }

                try
                {
                    if (JsonSerializer.Deserialize<RunEvent>(line, JsonOptions) is { } evt) events.Add(evt);
                    else badLines++;
                }
                catch (JsonException)
                {
                    // 崩溃时最后一行常是半截 JSON：跳过并计数，不因此丢掉整个台账。
                    badLines++;
                }
            }

            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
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
