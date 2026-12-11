using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XingYuan.Core.Hosting;

namespace XingYuan.Core.Ipc;

/// <summary>
/// 一条 Worker 消息。用“Kind + 通用字段”而不是强类型继承，是为了让协议演进（加方法、加事件）
/// 不需要改两端的序列化注册，也不会因为版本不同直接崩。
/// </summary>
public sealed class WireMessage
{
    public string Kind { get; set; } = "";
    public long RequestId { get; set; }
    public string? Method { get; set; }
    public string? Error { get; set; }
    public JsonNode? Data { get; set; }

    /// <summary>
    /// 握手。3-6 1B 起带上会话身份（<paramref name="session"/> 里的 account/region/generation）：
    /// App 靠它确认「连上的是哪个档案的后端」。只增字段不改版本，老 App 忽略不认识的键。
    /// </summary>
    public static WireMessage Hello(string workerVersion, int pid, string gameProcess, JsonObject? session = null)
    {
        var data = new JsonObject
        {
            ["protocolVersion"] = Protocol.Version,
            ["workerVersion"] = workerVersion,
            ["pid"] = pid,
            ["gameProcess"] = gameProcess,
        };

        if (session is not null)
        {
            // 深拷贝：JsonNode 带父指针，把已挂在别处的节点直接搬进来会抛「node already has a parent」。
            data["account"] = session["account"]?.DeepClone();
            data["region"] = session["region"]?.DeepClone();
            data["generation"] = session["generation"]?.DeepClone();
        }

        return new WireMessage { Kind = Kinds.Hello, Data = data };
    }

    /// <summary>
    /// 心跳。<paramref name="scene"/> 是当前观察会话的场景名（0-1-2 新增，缺省 unknown）；
    /// <paramref name="capability"/> 是三态能力（3-6 1B 新增，缺省时不写这两个键）。
    /// 只增字段不改方法名：旧 App 解析时会忽略不认识的键，<see cref="Protocol.Version"/> 保持 1。
    /// </summary>
    public static WireMessage Heartbeat(
        double fps, long droppedFrames, string captureMode, string state, string scene = "unknown",
        CapabilityState? capability = null)
    {
        var data = new JsonObject
        {
            ["fps"] = fps,
            ["dropped"] = droppedFrames,
            ["captureMode"] = captureMode,
            ["state"] = state,
            ["scene"] = scene,
            ["at"] = DateTimeOffset.Now.ToString("O"),
        };

        if (capability is not null)
        {
            data["capability"] = capability.Value.Wire;
            data["capabilityReason"] = capability.Value.Reason;
        }

        return new WireMessage { Kind = Kinds.Heartbeat, Data = data };
    }

    public static WireMessage Command(long requestId, string method, JsonNode? args = null) => new()
    {
        Kind = Kinds.Command,
        RequestId = requestId,
        Method = method,
        Data = args,
    };

    public static WireMessage Reply(long requestId, bool ok, string? error = null, JsonNode? data = null) => new()
    {
        Kind = Kinds.Reply,
        RequestId = requestId,
        Error = ok ? null : error ?? "failed",
        Data = data,
    };

    public static WireMessage Event(string topic, JsonNode? data = null) => new()
    {
        Kind = Kinds.Event,
        Method = topic,
        Data = data,
    };
}

public static class Kinds
{
    public const string Hello = "hello";
    public const string Heartbeat = "heartbeat";
    public const string Command = "command";
    public const string Reply = "reply";
    public const string Event = "event";
}

public static class Methods
{
    public const string StartTask = "StartTask";
    public const string Stop = "Stop";
    public const string Pause = "Pause";
    public const string Resume = "Resume";
    public const string QueryState = "QueryState";
    public const string SetConfig = "SetConfig";
    public const string CapturePreview = "CapturePreview";
    /// <summary>App 指定游戏窗口（hwnd）：Worker 校验进程名与 IsWindow 后存为采集/点击目标。</summary>
    public const string SetGameWindow = "SetGameWindow";
    /// <summary>0-6 回放骨架：开始把当前画面与输入动作录进磁盘。</summary>
    public const string RecordStart = "RecordStart";
    public const string RecordStop = "RecordStop";
    /// <summary>0-6：把录制里的帧重新发出来，并用假输入重演动作序列，返回动作序列哈希。</summary>
    public const string ReplayRun = "ReplayRun";
    /// <summary>0-5 零漂移探测：移动一次光标并回读系统里的真实位置（可选带一次点击）。</summary>
    public const string InputProbe = "InputProbe";
    /// <summary>0-7 诊断包：把帧时间线、步骤时间线、日志尾部与一张缩略图打成一个 zip 落盘。</summary>
    public const string ExportDiagnostics = "ExportDiagnostics";
    /// <summary>3-4 历史库：分块暂存载荷（每块 &lt; 4 MiB 帧上限，首块带令牌）。</summary>
    public const string HistoryStage = "HistoryStage";

    /// <summary>3-4 历史库：末块核对（条数 + 摘要 + 代次）后一事务发布。</summary>
    public const string HistoryCommit = "HistoryCommit";

    /// <summary>3-4 历史库：丢弃未提交暂存（断连/取消/切档案都走它）。</summary>
    public const string HistoryAbort = "HistoryAbort";

    /// <summary>3-4 历史库：撤销一批（只移除该批归属，不物理删行）。</summary>
    public const string HistoryRevoke = "HistoryRevoke";

    /// <summary>3-4 历史库：统计汇总（分母＝已确认记录）。</summary>
    public const string HistorySummary = "HistorySummary";

    /// <summary>3-4 历史库：分页查询。</summary>
    public const string HistoryQuery = "HistoryQuery";

    /// <summary>3-4 截图识别：隔离子进程调外部 OCR；缺组件时回 ocr-unavailable。</summary>
    public const string GachaOcr = "GachaOcr";
}

public static class Protocol
{
    /// <summary>协议版本。版本不一致直接拒绝连接，不做兼容层——兼容层是后期最大的坑。</summary>
    public const int Version = 1;

    /// <summary>单条消息上限。超过即断开，避免恶意/异常端把内存吃满。</summary>
    public const int MaxMessageBytes = 4 * 1024 * 1024;

    /// <summary>
    /// 管道名 = 固定前缀 + 用户名 + 随机令牌。令牌让名字不可猜（默认安全描述符允许同机用户连接，
    /// 令牌是成本最低的第一道防线；真正的 ACL 收口见 docs 评审 P1-1 的后续项）。
    /// </summary>
    public const string PipePrefix = "XingYuan.Worker";

    public static string PipeName(string userName, string token = "") =>
        string.IsNullOrEmpty(token)
            ? $"{PipePrefix}.{Sanitize(userName)}"
            : $"{PipePrefix}.{Sanitize(userName)}.{Sanitize(token)}";

    private static string Sanitize(string value) =>
        new(value.Where(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-').ToArray());
}

/// <summary>
/// 长度前缀（4 字节小端）+ UTF-8 JSON 的分帧读写。
/// 本机 IPC 用 JSON 足够快（心跳 1 条/秒、事件是几十字节），后续需要更快再换 MessagePack。
/// </summary>
public static class PipeFraming
{
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task WriteAsync(Stream stream, WireMessage message, CancellationToken ct = default)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, Options);
        if (payload.Length > Protocol.MaxMessageBytes)
        {
            throw new InvalidOperationException($"message too large: {payload.Length}");
        }

        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<WireMessage?> ReadAsync(Stream stream, CancellationToken ct = default)
    {
        var header = new byte[4];
        var read = await ReadExactAsync(stream, header, ct).ConfigureAwait(false);
        if (!read) return null;

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > Protocol.MaxMessageBytes) return null;

        var payload = new byte[length];
        if (!await ReadExactAsync(stream, payload, ct).ConfigureAwait(false)) return null;

        return JsonSerializer.Deserialize<WireMessage>(payload, Options);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] target, CancellationToken ct)
    {
        var offset = 0;
        while (offset < target.Length)
        {
            var n = await stream.ReadAsync(target.AsMemory(offset), ct).ConfigureAwait(false);
            if (n == 0) return false;
            offset += n;
        }

        return true;
    }
}
