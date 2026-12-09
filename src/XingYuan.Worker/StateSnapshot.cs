using System.Text.Json.Nodes;
using XingYuan.Core.Input;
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
        ObserveHost observe)
    {
        var json = capture.Describe();
        // 字段名与拆分前保持一致：App 与集成场景都按名字取值，顺序无所谓。
        json["state"] = state.Value;
        json["paused"] = pause.IsPaused;
        json["heldKeys"] = heldKeys?.HeldKeyCount ?? 0;
        json["heldButtons"] = heldKeys?.HeldButtonCount ?? 0;
        json["gameHandle"] = $"0x{tasks.GameHandle:X}";
        json["lastTask"] = tasks.LastOutcome?.TaskId;
        json["runningTask"] = tasks.CurrentTask;
        json["lastStatus"] = tasks.LastOutcome?.Status.ToString();
        json["lastReason"] = tasks.LastOutcome?.Reason;
        json["inputBackend"] = input.Backend.Name;

        // 场景与中断字段（1-2）。DeepClone 不能省：JsonNode 只能有一个父节点，
        // 直接把 Describe() 里的节点挂上来会在第二次 QueryState 时抛 "node already has a parent"。
        foreach (var pair in observe.Describe())
        {
            json[pair.Key] = pair.Value?.DeepClone();
        }

        return json;
    }
}
