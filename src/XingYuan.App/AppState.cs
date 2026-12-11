using System.Text.Json.Nodes;

namespace XingYuan.App;

/// <summary>
/// 界面侧的一份状态快照。心跳与 QueryState 的回包都收敛到这里，页面只读它、不自己解析 JSON。
/// 字段名与 Worker 的状态快照一一对应——改名等于改协议，所以解析只写在 Apply* 里这一处。
/// </summary>
internal sealed class AppState
{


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

    /// <summary>游戏窗口标题（gameHandle 非空时 Worker 带回）。</summary>
    public string? GameTitle { get; set; }

    /// <summary>游戏进程名（如 AzurPromilia.exe）。</summary>
    public string? GameProcess { get; set; }

    /// <summary>是否处于「App 指定窗口」模式（下发过 SetGameWindow 且覆盖仍有效）。</summary>
    public bool GameWindowSelected { get; set; }

    public string? RunningTask { get; set; }

    public string? LastTask { get; set; }

    public string? LastStatus { get; set; }

    public string? LastReason { get; set; }

    /// <summary>最近一次运行的 runId（P1-02）：发起方按它认「这条结论是不是我这次」。</summary>
    public string? LastRunId { get; set; }

    public int ChainIndex { get; set; }

    public int ChainLength { get; set; }

    public string? ChainStatus { get; set; }

    public string? ChainLastReason { get; set; }

    public string? ResumeFrom { get; set; }

    /// <summary>真正支持从中间续跑的运行（实时任务与组合运行不在其中）。</summary>
    public List<ResumableRun> Resumable { get; } = new();

    /// <summary>最近几条运行（含不支持续跑的），发起方按 runId 认领自己那次的终态（P1-02）。</summary>
    public List<RecentRun> Recent { get; } = new();

    public string? RunStore { get; set; }

    public string? RunStorePath { get; set; }

    public string? StorageFallback { get; set; }

    /// <summary>紧急停止热键（F10）的注册结果码：registered / polled；空表示还没收到服务状态。</summary>
    public string? EmergencyHotkey { get; set; }

    public int TargetFps { get; set; }

    public string? OutputFormat { get; set; }

    public int FramePoolSize { get; set; }

    public string? FrameSize { get; set; }

    public bool AspectOk { get; set; }

    public string? Device { get; set; }

    public double? CopyMs { get; set; }

    public int HeldKeys { get; set; }

    public int HeldButtons { get; set; }

    // ===== 定位（地图追踪要「我在哪」）=====

    /// <summary>定位给出的世界坐标 X（米）；没有定位就是 null。</summary>
    public double? PositionX { get; set; }

    /// <summary>定位给出的世界坐标 Z（米）。</summary>
    public double? PositionZ { get; set; }

    /// <summary>朝向（度）；<see cref="PositionFacingAvailable"/> 为 false 时不可信。</summary>
    public double PositionFacing { get; set; }

    public bool PositionFacingAvailable { get; set; }

    /// <summary>定位认出来的地图编号（与地图包编号同一套）。</summary>
    public string? PositionMapId { get; set; }

    /// <summary>定位是否新鲜可用。</summary>
    public bool PositionFresh { get; set; }

    public int PositionAgeMs { get; set; }

    /// <summary>没定位时的中文原因（Worker 给的说法）。</summary>
    public string? PositionReason { get; set; }

    /// <summary>有没有可信的当前坐标：坐标非空且定位新鲜。</summary>
    public bool HasPosition => PositionFresh && PositionX is not null && PositionZ is not null;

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
        GameTitle = Text(data, "gameTitle");
        GameProcess = Text(data, "gameProcess");
        GameWindowSelected = Bool(data, "gameWindowSelected");

        RunningTask = Text(data, "runningTask");
        LastTask = Text(data, "lastTask");
        LastStatus = Text(data, "lastStatus");
        LastReason = Text(data, "lastReason");
        LastRunId = Text(data, "lastRunId");
        ChainIndex = (int)Num(data, "chainIndex");
        ChainLength = (int)Num(data, "chainLength");
        ChainStatus = Text(data, "chainStatus");
        ChainLastReason = Text(data, "chainLastReason");
        ResumeFrom = Text(data, "resumeFrom");

        RunStore = Text(data, "runStore");
        RunStorePath = Text(data, "runStorePath");
        StorageFallback = Text(data, "storageFallback");
        EmergencyHotkey = Text(data, "emergencyHotkey");

        TargetFps = (int)Num(data, "targetFps");
        OutputFormat = Text(data, "outputFormat");
        FramePoolSize = (int)Num(data, "framePoolSize");
        FrameSize = Text(data, "frameSize");
        AspectOk = Bool(data, "aspectOk");
        Device = Text(data, "device");
        CopyMs = data["copyMs"] is { } copy ? copy.GetValue<double>() : null;
        HeldKeys = (int)Num(data, "heldKeys");
        HeldButtons = (int)Num(data, "heldButtons");

        // 定位字段只有 QueryState 回包里有：缺键时保持上一次的值，别让一次心跳把位置抹成空。
        if (data is JsonObject pos && (pos["positionX"] is not null || pos["positionReason"] is not null))
        {
            PositionX = pos["positionX"] is JsonValue px && px.TryGetValue<double>(out var slashX) ? slashX : null;
            PositionZ = pos["positionZ"] is JsonValue pz && pz.TryGetValue<double>(out var slashZ) ? slashZ : null;
            PositionFacing = Num(pos, "positionFacing");
            PositionFacingAvailable = Bool(pos, "positionFacingAvailable");
            PositionMapId = Text(pos, "positionMapId");
            PositionFresh = Bool(pos, "positionFresh");
            PositionAgeMs = (int)Num(pos, "positionAgeMs");
            PositionReason = Text(pos, "positionReason");
        }

        Recent.Clear();
        if (data["recentRuns"] is JsonArray recent)
        {
            foreach (var run in recent.OfType<JsonObject>())
            {
                Recent.Add(new RecentRun(
                    Text(run, "runId") ?? string.Empty,
                    Text(run, "taskId") ?? string.Empty,
                    Text(run, "status") ?? string.Empty,
                    Text(run, "error"),
                    Text(run, "endedAt"),
                    Bool(run, "hasEnd")));
            }
        }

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

/// <summary>一条最近运行（不筛续跑资格），用于按 runId 认领终态（P1-02）。</summary>
internal sealed record RecentRun(
    string RunId,
    string TaskId,
    string Status,
    string? Error,
    string? EndedAt,
    bool HasEnd);
