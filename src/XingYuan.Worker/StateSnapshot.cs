using System.Text.Json.Nodes;
using XingYuan.Core.Input;
using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;

namespace XingYuan.Worker;

/// <summary>
/// QueryState / 诊断包 <c>state.json</c> 的那份状态快照。
///
/// 从 <see cref="WorkerHost"/> 搬出来（1-2）：宿主只做接线，字段列表是“谁能被外部看见”的清单，
/// 每加一个字段都要动它——留在宿主的 400 行红线里迟早撞墙。搬出来还有个好处：
/// 这一份 JSON 同时被 <see cref="DiagnosticsController"/> 的导出复用，口径天然一致。
/// </summary>
internal static class StateSnapshot
{
    public static JsonObject Build(
        CaptureController capture,
        WorkerState state,
        PauseToken pause,
        HeldKeyStore? heldKeys,
        TaskLauncher tasks,
        InputArbiter input,
        ObserveHost observe,
        IRunLedgerStore rawStore)
    {
        var json = capture.Describe();
        // 字段名与拆分前保持一致：App 与集成场景都按名字取值，顺序无所谓。
        json["state"] = state.Value;
        json["paused"] = pause.IsPaused;
        json["heldKeys"] = heldKeys?.HeldKeyCount ?? 0;
        json["heldButtons"] = heldKeys?.HeldButtonCount ?? 0;
        json["gameHandle"] = $"0x{tasks.GameHandle:X}";
        // 顶栏合并胶囊（游戏窗口）需要的事实：是否找到、标题、进程名，以及 App 是否明确指定过窗口。
        // 只增字段不改口径；任务从未绑定窗口时 gameFound=false（胶囊显示「已断开」）。
        json["gameFound"] = tasks.GameHandle != 0;
        if (tasks.GameHandle != 0)
        {
            json["gameTitle"] = GameWindowFinder.Title(tasks.GameHandle);
            json["gameProcess"] = GameWindowFinder.ProcessNameOf(tasks.GameHandle);
        }

        json["gameWindowSelected"] = tasks.WindowOverride is not null;
        json["lastTask"] = tasks.LastOutcome?.TaskId;
        json["runningTask"] = tasks.CurrentTask;
        json["lastStatus"] = tasks.LastOutcome?.Status.ToString();
        json["lastReason"] = tasks.LastOutcome?.Reason;
        // 本次运行的唯一标识（P1-02）：App 按 runId 认「这条回包/这条结论是不是我发起的」，
        // 不再拿 taskId 猜——否则快照里留着的上一次成功会被当成新一次的成功。
        json["lastRunId"] = tasks.LastOutcome?.RunId;
        json["inputBackend"] = input.Backend.Name;

        // 场景与中断字段（1-2）。DeepClone 不能省：JsonNode 只能有一个父节点，
        // 直接把 Describe() 里的节点挂上来会在第二次 QueryState 时抛 "node already has a parent"。
        foreach (var pair in observe.Describe())
        {
            json[pair.Key] = pair.Value?.DeepClone();
        }

        // 一条龙进度（1-3）。TaskChainRunner 对单任务也跑（链长 1），所以键总在，
        // 只是单任务的 chainLength 恒为 1 —— App 与场景都按 chainLength 判断要不要显示进度。
        if (tasks.Chain is { } chain)
        {
            json["chainIndex"] = chain.Index;
            json["chainLength"] = chain.Length;
            json["chainStatus"] = chain.Status.ToString();
            json["chainLastReason"] = chain.LastReason;
        }

        json["resumeFrom"] = tasks.ResumeFrom;
        json["resumableRuns"] = DescribeResumable(rawStore, tasks);
        // 最近几条运行（含不支持续跑的）：发起方按 runId 找自己那次，
        // 任务被别的运行顶掉之后仍能拿到终态与原因（P1-02）。
        json["recentRuns"] = DescribeRecent(rawStore);

        // 1-9：存储自述进快照。降级（库损坏 / 原生库缺失 → 回退 JSONL）必须能被外部看见，
        // 否则“怎么突然少了几天台账”只能靠翻日志猜。
        json["runStore"] = rawStore.Info.Kind;
        json["runStorePath"] = rawStore.Info.Location;
        json["storageFallback"] = rawStore.Info.Fallback;

        // 分发与桌面体验（C5）：F10 全局热键的注册结果。
        // 注册不上时 Worker 会降级成轮询（功能还在，只是多花一点 CPU），界面必须说明白，
        // 别让人以为热键彻底没用了。
        json["emergencyHotkey"] = HotkeyState.Mode;
        return json;
    }

    /// <summary>
    /// 最近几条可续的运行（≤5）。走存储侧的摘要查询，绝不逐次扫盘：QueryState 会被看门狗每秒问一次。
    /// 「已正常跑完的不列」这条口径已经由 <see cref="IRunLedgerStore.RecentRuns"/> 两种实现共同保证，
    /// 这里不再重复过滤——重复的判据只会让两处慢慢分叉。
    /// </summary>
    /// <remarks>
    /// 声明“不支持中间续跑”的任务（拾取 / 剧情跳过）一律不列：它们中途取消时照样写了检查点，
    /// 列出来就是个点了会被后台拒绝的假承诺（界面计划第十节第二条）。
    /// </remarks>
    private static JsonArray DescribeResumable(IRunLedgerStore rawStore, TaskLauncher tasks)
    {
        var runs = new JsonArray();
        foreach (var summary in rawStore.RecentRuns(5))
        {
            if (!tasks.SupportsResume(summary.Run.TaskId)) continue;

            runs.Add(new JsonObject
            {
                ["runId"] = summary.Run.RunId,
                ["taskId"] = summary.Run.TaskId,
                ["status"] = summary.Run.Status.ToString(),
                ["error"] = summary.Run.Error,
                ["doneSteps"] = summary.DoneSteps,
                ["endedAt"] = summary.Run.EndedAt?.ToString("O"),
                ["hasEnd"] = summary.HasEnd,
            });
        }

        return runs;
    }

    /// <summary>
    /// 最近几条运行，不带续跑过滤（P1-02）。发起方（例如地图页传送）按 runId 找自己那次，
    /// 即使随后又开了别的任务，也还能读到终态与原因；任务刚结束还没落盘时由
    /// <c>lastRunId</c> + <c>lastStatus</c> 兜住。
    /// </summary>
    private static JsonArray DescribeRecent(IRunLedgerStore rawStore)
    {
        var runs = new JsonArray();
        foreach (var summary in rawStore.RecentRuns(5))
        {
            runs.Add(new JsonObject
            {
                ["runId"] = summary.Run.RunId,
                ["taskId"] = summary.Run.TaskId,
                ["status"] = summary.Run.Status.ToString(),
                ["error"] = summary.Run.Error,
                ["endedAt"] = summary.Run.EndedAt?.ToString("O"),
                ["hasEnd"] = summary.HasEnd,
            });
        }

        return runs;
    }
}
