using System.Text.Json;
using System.Text.Json.Serialization;
using XingYuan.Core.Tasks;

namespace XingYuan.Core.Storage;

/// <summary>
/// JSONL 台账的纯读取器：解析一个文件里的全部事件，把事件折叠成 <see cref="RunLedger"/>。
///
/// 从 <see cref="JsonlRunStore"/> 抽出来（1-9）有两个理由：
/// 一是换存储实现后文件里的解析与折叠语义必须还能被复用——1-9 的一次性导入走的就是这条路；
/// 二是导入路径若和回读路径各写一份，“哪些步算跑过”会慢慢分叉，旧台账导进来就少跑或重跑。
///
/// 只读、无状态：调用方给路径，拿事件列表或台账，不碰任何文件句柄生命周期。
/// </summary>
public static class JsonlLedgerReader
{
    /// <summary>单个台账的上限：超过就判“不可续”，绝不截断头部（截断会让早期步骤重跑）。</summary>
    public const int MaxLedgerLines = 200_000;

    public const long MaxLedgerBytes = 8L * 1024 * 1024;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    /// <summary>
    /// 读一个台账文件。返回 false 表示文件打不开（IO/权限）；
    /// <paramref name="tooLarge"/> 表示超上限（此时调用方必须判“不可续”，不得用空列表继续）。
    /// 半截行（崩溃时最后一行常是半截 JSON）只计数，不因此丢掉整个台账。
    /// </summary>
    public static bool TryReadEvents(
        string path, out List<JsonlRunStore.RunEvent> events, out bool tooLarge, out int badLines)
    {
        events = new List<JsonlRunStore.RunEvent>();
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
                    if (JsonSerializer.Deserialize<JsonlRunStore.RunEvent>(line, JsonOptions) is { } evt) events.Add(evt);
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

    /// <summary>
    /// 只取一个台账**尾部**的 <paramref name="maxCount"/> 条事件（保持文件里的先后顺序）。
    /// 诊断时间线只需要「刚才那一段」，而单份台账能到 8MB / 20 万行——整份解析完再裁
    /// 会把一次导出拖成几秒，所以这里流式读、只留一个定长队列。
    /// <paramref name="tooLarge"/> 表示文件超上限被整份跳过（与 <see cref="TryReadEvents"/> 同口径，不截断使用）。
    /// </summary>
    public static bool TryReadTailEvents(
        string path, int maxCount, out List<JsonlRunStore.RunEvent> events, out bool tooLarge)
    {
        events = new List<JsonlRunStore.RunEvent>();
        tooLarge = false;
        if (maxCount <= 0) return true;

        try
        {
            if (new FileInfo(path).Length > MaxLedgerBytes)
            {
                tooLarge = true;
                return false;
            }

            var ring = new Queue<JsonlRunStore.RunEvent>(Math.Min(maxCount, 1024));
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (line.Length == 0) continue;
                JsonlRunStore.RunEvent? evt;
                try
                {
                    evt = JsonSerializer.Deserialize<JsonlRunStore.RunEvent>(line, JsonOptions);
                }
                catch (JsonException)
                {
                    continue; // 崩溃时的半截行：跳过，不因此丢掉整条时间线
                }

                if (evt is null) continue;
                ring.Enqueue(evt);
                while (ring.Count > maxCount) ring.Dequeue();
            }

            events = ring.ToList();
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

    /// <summary>
    /// 把事件折叠成台账。<paramref name="memory"/> 是本进程的写入缓冲镜像（覆盖文件里还没有的行）；
    /// 同一 stepId 以最后一条为准（重试会先写 Running 再写 Succeeded）；
    /// 没有 <c>run.end</c> 一律按“中断且可续”处理（<c>HasEnd=false</c>、<c>Reason="interrupted"</c>）。
    /// </summary>
    public static RunLedger BuildLedger(
        string fallbackRunId,
        List<JsonlRunStore.RunEvent> events,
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
                    // 同一 run 重开（run.end 之后又来一条 run.start）：上一次的收尾结论作废，
                    // 否则重开的运行会被读成「已结束但还在跑」，续跑计划直接判 already-succeeded。
                    // started_at 仍保留最早那条：与 SQLite 侧 ON CONFLICT 的口径一致。
                    endStatus = null;
                    endDetail = null;
                    endedAt = null;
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
}
