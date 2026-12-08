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
        => Append(runId, new RunEvent("run.end", string.Empty, runId, status, error));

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
            using var stream = new FileStream(RunFile(runId), FileMode.Append, FileAccess.Write, FileShare.Read, 4096);
            using var writer = new StreamWriter(stream);
            writer.Write(line);
            writer.Flush();
            stream.Flush(true);
        }
    }

    private static string Sanitize(string value) =>
        string.Join("_", value.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));

    public void Dispose()
    {
    }

    public sealed record RunEvent(string Kind, string StepId, string RunId, TaskRunStatus Status, string? Detail)
    {
        public DateTimeOffset At { get; init; } = DateTimeOffset.Now;
    }
}
