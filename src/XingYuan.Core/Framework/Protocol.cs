using MessagePack;
using System.Buffers.Binary;
namespace XingYuan.Core.Framework;
public enum TaskState { Idle, Starting, Running, Paused, Stopping, Completed, Failed, Disconnected, Cancelled }
public enum MessageKind { Hello, HelloAck, Request, Response, Event, Heartbeat }
[MessagePackObject]
public sealed class WireMessage
{
    [Key(0)] public int Version { get; set; } = 1;
    [Key(1)] public MessageKind Kind { get; set; }
    [Key(2)] public string RequestId { get; set; } = "";
    [Key(3)] public string Method { get; set; } = "";
    [Key(4)] public string RunId { get; set; } = "";
    [Key(5)] public TaskState State { get; set; }
    [Key(6)] public int Progress { get; set; }
    [Key(7)] public string Error { get; set; } = "";
    [Key(8)] public long WindowHandle { get; set; }
    [Key(9)] public string SessionId { get; set; } = "";
    public void Validate()
    {
        if (Version != 1) throw new InvalidDataException("protocol_version");
        if (!Enum.IsDefined(Kind) || !Enum.IsDefined(State) || Progress is < 0 or > 100) throw new InvalidDataException("invalid_field");
        if (new[] {RequestId, Method, RunId, Error, SessionId}.Any(s => s is null || s.Length > 4096)) throw new InvalidDataException("invalid_string");
        if ((Kind is MessageKind.Request or MessageKind.Response) && !Guid.TryParse(RequestId, out _)) throw new InvalidDataException("request_id");
        if (Kind == MessageKind.Request && Method is not ("StartTask" or "Pause" or "Resume" or "Stop" or "QueryState" or "Shutdown")) throw new InvalidDataException("unknown_method");
    }
}
public static class MessageCodec
{
    public const int ControlLimit = 1024 * 1024, EventLimit = 16 * 1024 * 1024;
    private static readonly MessagePackSerializerOptions Options = MessagePackSerializerOptions.Default;
    public static byte[] Encode(WireMessage message)
    {
        message.Validate();
        var body = MessagePackSerializer.Serialize(message, Options);
        if (body.Length > Limit(message)) throw new InvalidDataException("oversized_message");
        var packet = new byte[body.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(packet, body.Length);
        body.CopyTo(packet, 4); return packet;
    }
    private static int Limit(WireMessage m) => m.Kind == MessageKind.Event ? EventLimit : ControlLimit;
    public static async Task<WireMessage> ReadAsync(Stream stream, CancellationToken ct = default, int maximum = EventLimit)
    {
        var header = new byte[4]; await stream.ReadExactlyAsync(header, ct);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > maximum) throw new InvalidDataException("invalid_length");
        var body = new byte[length]; await stream.ReadExactlyAsync(body, ct);
        var message = MessagePackSerializer.Deserialize<WireMessage>(body, Options) ?? throw new InvalidDataException("null_message");
        message.Validate();
        if (length > Limit(message)) throw new InvalidDataException("oversized_message");
        return message;
    }
}
public sealed class MessageConnection(Stream stream) : IAsyncDisposable
{
    private readonly SemaphoreSlim writeLock = new(1);
    public Task<WireMessage> ReadAsync(CancellationToken ct = default, int maximum = MessageCodec.EventLimit) => MessageCodec.ReadAsync(stream, ct, maximum);
    public async Task SendAsync(WireMessage message, CancellationToken ct = default)
    {
        var bytes = MessageCodec.Encode(message);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        await writeLock.WaitAsync(timeout.Token);
        try { await stream.WriteAsync(bytes, timeout.Token); await stream.FlushAsync(timeout.Token); }
        finally { writeLock.Release(); }
    }
    public async ValueTask DisposeAsync() { await stream.DisposeAsync(); }
}

