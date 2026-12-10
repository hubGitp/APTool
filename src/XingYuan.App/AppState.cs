using System.Text.Json.Nodes;

namespace XingYuan.App;

/// <summary>
/// 界面侧的一份状态快照。心跳与 QueryState 的回包都收敛到这里，页面只读它、不自己解析 JSON。
/// 字段名与 Worker 的状态快照一一对应——改名等于改协议，所以解析只写在 Apply* 里这一处。
/// </summary>
internal sealed class AppState
{
    public bool Connected { get; set; }

    public bool Connecting { get; set; }

    /// <summary>服务状态的中文说法（未连接 / 已连接 / 运行中 / 已暂停 / 失联…）。</summary>
    public string WorkerState { get; set; } = "未连接";

    public bool Paused { get; set; }

    public double Fps { get; set; }

    public long Dropped { get; set; }

    public string CaptureMode { get; set; } = "--";

    public string? CaptureFallback { get; set; }

    public string? CaptureError { get; set; }

    public string Scene { get; set; } = "场景 --";

    public bool GameFound { get; set; }

    public string? RunningTask { get; set; }

    public string? LastTask { get; set; }

    public string? LastStatus { get; set; }

    public string? LastReason { get; set; }

    public int ChainIndex { get; set; }

    public int ChainLength { get; set; }

    public string? ChainStatus { get; set; }

    public string? ChainLastReason { get; set; }

    public string? ResumeFrom { get; set; }

    /// <summary>真正支持从中间续跑的运行（实时任务与组合运行不在其中）。</summary>
    public List<ResumableRun> Resumable { get; } = new();

    public string? RunStore { get; set; }

    public string? RunStorePath { get; set; }

    public string? StorageFallback { get; set; }

    public int TargetFps { get; set; }

    public string? OutputFormat { get; set; }

    public int FramePoolSize { get; set; }

    public string? FrameSize { get; set; }

    public bool AspectOk { get; set; }

    public string? Device { get; set; }

    public double? CopyMs { get; set; }

    public int HeldKeys { get; set; }

    public int HeldButtons { get; set; }

    /// <summary>有没有任务在跑（runningTask 非空）。</summary>
    public bool TaskRunning => !string.IsNullOrEmpty(RunningTask);

    /// <summary>采集有没有出帧：没出帧时任务页主按钮要禁用并说明原因。</summary>
    public bool HasFrames => Fps > 0;

    /// <summary>心跳（每秒一条）：只带帧率、丢帧、采集方式、状态、场景。</summary>
    public void ApplyHeartbeat(JsonNode? data)
    {
        Fps = Num(data, "fps");
        Dropped = (long)Num(data, "dropped");
        CaptureMode = UiText.CaptureMode(Text(data, "captureMode"));
        WorkerState = UiText.WorkerState(Text(data, "state"));
        Scene = UiText.Scene(Text(data, "scene"));
    }

    /// <summary>QueryState 回包：链进度、上次运行、可续列表、存储自述、采集配置都在这里。</summary>
    public void ApplyState(JsonNode? data)
    {
        if (data is null) return;

        Fps = Num(data, "fps");
        Dropped = (long)Num(data, "dropped");
        CaptureMode = UiText.CaptureMode(Text(data, "captureMode"));
        CaptureFallback = Text(data, "captureFallback");
        CaptureError = Text(data, "captureError");
        WorkerState = UiText.WorkerState(Text(data, "state"));
        Paused = Bool(data, "paused");
        Scene = UiText.Scene(Text(data, "scene"));

        var handle = Text(data, "gameHandle");
        GameFound = !string.IsNullOrEmpty(handle) && handle != "0x0";

        RunningTask = Text(data, "runningTask");
        LastTask = Text(data, "lastTask");
        LastStatus = Text(data, "lastStatus");
        LastReason = Text(data, "lastReason");
        ChainIndex = (int)Num(data, "chainIndex");
        ChainLength = (int)Num(data, "chainLength");
        ChainStatus = Text(data, "chainStatus");
        ChainLastReason = Text(data, "chainLastReason");
        ResumeFrom = Text(data, "resumeFrom");

        RunStore = Text(data, "runStore");
        RunStorePath = Text(data, "runStorePath");
        StorageFallback = Text(data, "storageFallback");

        TargetFps = (int)Num(data, "targetFps");
        OutputFormat = Text(data, "outputFormat");
        FramePoolSize = (int)Num(data, "framePoolSize");
        FrameSize = Text(data, "frameSize");
        AspectOk = Bool(data, "aspectOk");
        Device = Text(data, "device");
        CopyMs = data["copyMs"] is { } copy ? copy.GetValue<double>() : null;
        HeldKeys = (int)Num(data, "heldKeys");
        HeldButtons = (int)Num(data, "heldButtons");

        Resumable.Clear();
        if (data["resumableRuns"] is JsonArray runs)
        {
            foreach (var run in runs.OfType<JsonObject>())
            {
                Resumable.Add(new ResumableRun(
                    Text(run, "runId") ?? string.Empty,
                    Text(run, "taskId") ?? string.Empty,
                    Text(run, "status") ?? string.Empty,
                    Text(run, "error"),
                    (int)Num(run, "doneSteps"),
                    Text(run, "endedAt"),
                    Bool(run, "hasEnd")));
            }
        }
    }

    private static string? Text(JsonNode? data, string key)
    {
        if (data is not JsonObject obj || obj[key] is not { } node) return null;
        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node.ToString();
    }

    private static double Num(JsonNode? data, string key)
        => data is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue<double>(out var number)
            ? number
            : 0;

    private static bool Bool(JsonNode? data, string key)
        => data is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
}

/// <summary>一条可续运行（只列真正支持从中间续跑的）。</summary>
internal sealed record ResumableRun(
    string RunId,
    string TaskId,
    string Status,
    string? Error,
    int DoneSteps,
    string? EndedAt,
    bool HasEnd);
