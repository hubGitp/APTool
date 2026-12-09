using System.Text.Json.Nodes;

namespace XingYuan.Core.Tasks;

/// <summary>段级失败策略：默认停下来，也可继续跑后面的段并在链结论里标“部分完成”。</summary>
public enum ChainFailPolicy
{
    /// <summary>一段失败就停下整条链（默认，安全）。</summary>
    Stop = 0,
    /// <summary>一段失败继续下一段（日常收菜这类“能跑多少算多少”的链）。</summary>
    Continue = 1,
}

public enum ChainStatus
{
    Idle = 0,
    Running = 1,
    Succeeded = 2,
    Failed = 3,
    Canceled = 4,
}

/// <summary>链里的一段：任务名 + 这段自己的参数（单任务时就是 StartTask.data）。</summary>
public sealed record TaskChainStep(string TaskId, JsonNode? Args = null);

public sealed record ChainStepResult(
    int Index,
    string TaskId,
    string RunId,
    TaskRunStatus Status,
    string? Reason,
    TimeSpan Elapsed);

public sealed record ChainResult(ChainStatus Status, IReadOnlyList<ChainStepResult> Steps, string? LastReason);

/// <summary>链的实时进度。StateSnapshot 直接读它，不再维护第二份状态字。</summary>
public sealed record ChainProgress(int Index, int Length, ChainStatus Status, string? LastReason);

/// <summary>
/// <c>StartTask.chain</c> 的解析：元素可以是任务名字符串，也可以是带 <c>args</c> 的对象。
/// </summary>
/// <remarks>
/// 对象形式只为一个用途：给链里的某一段传自己的参数（自测要把“第 N 步必失败”塞给指定段）。
/// 业务链用字符串就够，别把参数铺满整条链——链的参数应该在各自模块里，不在这条命令里。
/// </remarks>
public static class TaskChainParser
{
    /// <summary>一条链最多 20 段：再多就该拆成几个链任务，而不是一条命令跑一晚上。</summary>
    public const int MaxSteps = 20;

    public static bool TryParse(JsonNode? node, out IReadOnlyList<TaskChainStep> steps, out string? error)
    {
        steps = Array.Empty<TaskChainStep>();
        error = null;

        if (node is null) return true;
        if (node is not JsonArray array)
        {
            error = "chain-not-array";
            return false;
        }

        if (array.Count == 0)
        {
            error = "chain-empty";
            return false;
        }

        if (array.Count > MaxSteps)
        {
            error = $"chain-too-long:{array.Count}>{MaxSteps}";
            return false;
        }

        var parsed = new List<TaskChainStep>(array.Count);
        for (var i = 0; i < array.Count; i++)
        {
            var item = array[i];
            if (item is JsonValue value && value.TryGetValue<string>(out var text))
            {
                if (string.IsNullOrWhiteSpace(text))
                {
                    error = $"chain-step-{i}:task-id-missing";
                    return false;
                }

                parsed.Add(new TaskChainStep(text, null));
                continue;
            }

            if (item is JsonObject obj
                && obj["taskId"]?.GetValue<string>() is { Length: > 0 } taskId)
            {
                parsed.Add(new TaskChainStep(taskId, obj["args"]?.DeepClone()));
                continue;
            }

            error = $"chain-step-{i}:invalid";
            return false;
        }

        steps = parsed;
        return true;
    }
}
