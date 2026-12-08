using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Threading.Channels;
namespace XingYuan.Core.Framework;
public sealed class WorkerClient : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<WireMessage>> pending = new();
    private readonly BoundedMessageQueue<WireMessage> events = new(256, m => m);
    private MessageConnection? connection;
    private Task? receive, heartbeat;
    private NamedPipeClientStream? pipeStream;
    private long lastHeartbeat;
    public long DroppedEvents => events.DroppedCount;
    public TaskState State { get; private set; } = TaskState.Disconnected;
    public string SessionId { get; private set; } = "";
    public IAsyncEnumerable<WireMessage> Events(CancellationToken ct = default) => events.ReadAllAsync(ct);
    public async Task ConnectAsync(string pipe, CancellationToken ct = default)
    {
        if (connection != null) throw new InvalidOperationException("Client instances are single-session.");
        var stream = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        pipeStream=stream; connection = new(stream);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await stream.ConnectAsync(timeout.Token);
            await connection.SendAsync(new() { Kind = MessageKind.Hello }, timeout.Token);
            var ack = await connection.ReadAsync(timeout.Token);
            if (ack.Kind != MessageKind.HelloAck || !Guid.TryParse(ack.SessionId, out _)) throw new InvalidDataException("hello_ack");
            SessionId = ack.SessionId; State = ack.State; lastHeartbeat = Environment.TickCount64;
            receive = ReceiveAsync(); heartbeat = HeartbeatAsync();
        }
        catch { await DisposeAsync(); throw; }
    }
    public async Task<WireMessage> RequestAsync(string method, long hwnd = 0, CancellationToken ct = default)
    {
        if (connection == null || lifetime.IsCancellationRequested) throw new IOException("disconnected");
        var id = Guid.NewGuid().ToString();
        var tcs = new TaskCompletionSource<WireMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = tcs;
        try
        {
            await connection.SendAsync(new() {Kind = MessageKind.Request, RequestId = id, Method = method, SessionId = SessionId, WindowHandle = hwnd}, ct);
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally { pending.TryRemove(id, out _); }
    }
    private async Task ReceiveAsync()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var m = await connection!.ReadAsync(lifetime.Token);
                if (m.SessionId != SessionId) throw new InvalidDataException("session_mismatch");
                if (m.Kind == MessageKind.Heartbeat) { Interlocked.Exchange(ref lastHeartbeat, Environment.TickCount64); continue; }
                if (m.Kind == MessageKind.Response && pending.TryGetValue(m.RequestId, out var waiter)) waiter.TrySetResult(m);
                else if (m.Kind == MessageKind.Event && !events.TryWrite(m)) throw new IOException("event_consumer_overflow");
                if (m.Kind == MessageKind.Event) State = m.State;
            }
        }
        catch (Exception ex) { Disconnect(ex); }
    }
    private async Task HeartbeatAsync()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                await connection!.SendAsync(new() {Kind = MessageKind.Heartbeat, SessionId = SessionId}, lifetime.Token);
                await Task.Delay(1000, lifetime.Token);
                if (Environment.TickCount64 - Interlocked.Read(ref lastHeartbeat) > 3000) throw new TimeoutException("heartbeat_timeout");
            }
        }
        catch (Exception ex) { Disconnect(ex); }
    }
    private void Disconnect(Exception ex)
    {
        State = TaskState.Disconnected; lifetime.Cancel(); pipeStream?.Dispose(); events.Complete();
        foreach (var waiter in pending.Values) waiter.TrySetException(ex);
    }
    public async ValueTask DisposeAsync()
    {
        Disconnect(new IOException("disconnected"));
        if (connection != null) await connection.DisposeAsync();
        if (receive != null) await receive;
        if (heartbeat != null) await heartbeat;
    }
}
