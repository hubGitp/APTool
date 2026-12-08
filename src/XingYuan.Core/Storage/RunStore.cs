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
/// 追加式运行台账：每行一条 JSON，写入用 FileStream + Flush，进程被杀也只丢最后一行。
/// </summary>
public sealed class JsonlRunStore : IRunStore, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    private readonly object _gate = new();
    private readonly string _directory;
    private readonly Dictionary<string, List<StepCheckpoint>> _checkpoints = new(StringComparer.Ordinal);

    // 每个 run 复用一个流：之前每一步都 open/close + Flush(true)（fsync），
    // 一条龙任务每秒几十步会把磁盘拖成瓶颈（评审 P1-7）。
    private readonly Dictionary<string, RunWriter> _writers = new(StringComparer.Ordinal);
    private const int FsyncEveryLines = 32;

    public JsonlRunStore(string directory)
    {
        _directory = directory;
        Directory.CreateDirectory(directory);
    }

    public string RunFile(string runId) => Path.Combine(_directory, $"{Sanitize(runId)}.jsonl");

    public void RunStarted(string taskId, string runId)
        => Append(runId, new RunEvent("run.start", taskId, runId, TaskRunStatus.Running, null));

    public void Step(string runId, string stepId, TaskRunStatus status, string? detail = null)
    {
        var checkpoint = new StepCheckpoint(runId, stepId, status, detail, DateTimeOffset.Now);
        lock (_gate)
        {
            if (!_checkpoints.TryGetValue(runId, out var list))
            {
                _checkpoints[runId] = list = new List<StepCheckpoint>();
            }

            list.Add(checkpoint);
            // 长跑任务（8h soak）步骤数可上万，内存里只保留最近一段，检查点以文件为准。
            if (list.Count > 200)
            {
                list.RemoveRange(0, list.Count - 200);
            }
        }

        Append(runId, new RunEvent("step", stepId, runId, status, detail));
    }

    public void RunFinished(string runId, TaskRunStatus status, string? error = null)
    {
        Append(runId, new RunEvent("run.end", string.Empty, runId, status, error));
        // run 结束就收盘：文件句柄不跨任务堆着，也顺便把最后几行 fsync 落稳。
        lock (_gate)
        {
            if (_writers.Remove(runId, out var writer)) writer.Dispose();
        }
    }

    public IReadOnlyList<StepCheckpoint> LoadCheckpoints(string runId)
    {
        lock (_gate)
        {
            return _checkpoints.TryGetValue(runId, out var list)
                ? list.ToArray()
                : Array.Empty<StepCheckpoint>();
        }
    }

    private void Append(string runId, RunEvent evt)
    {
        var line = JsonSerializer.Serialize(evt, JsonOptions) + Environment.NewLine;
        lock (_gate)
        {
            if (!_writers.TryGetValue(runId, out var writer))
            {
                _writers[runId] = writer = new RunWriter(RunFile(runId));
            }

            writer.WriteLine(line, forceFsync: evt.Kind == "run.end");
        }
    }

    /// <summary>单个 run 的追加写入器：缓冲写 + 每 N 行一次 fsync。</summary>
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

        public void WriteLine(string line, bool forceFsync)
        {
            _writer.Write(line);
            // NewLine 之后内核缓冲已拿到数据；fsync 只是保证掉电不丢，按批次做。
            if (forceFsync || ++_pending >= FsyncEveryLines)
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
    }
}
