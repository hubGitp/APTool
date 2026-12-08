using System.IO.Pipes;
using System.Threading.Channels;
using XingYuan.Core.Framework;
namespace XingYuan.Worker;
internal static class WorkerHost
{
    internal static async Task<int> RunAsync(string pipe,bool fake,CancellationToken shutdown,string? fakeFailure=null,string? dataDirectory=null)
    {
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        using IInputBackend input=fake?new FakeInputBackend():new SendInputBackend();
        var events=new BoundedMessageQueue<(WireMessage Message,TaskCompletionSource? Completion)>(256, e => e.Message);
        await using var runtime=new DemoRuntime(input,fake,m=> { if(!events.TryWrite((m,null))) lifetime.Cancel(); },fakeFailure,dataDirectory:dataDirectory);
        // F9 is a machine-global hotkey: if another Worker already owns it (or the desktop
        // rejects it), keep the IPC/capture worker alive and degrade to App-driven stop.
        using var hotkey=fake?null:TryCreateEmergencyHotkey(()=> { _=Task.Run(runtime.StopFromHotkeyAsync); });
        using var server=new NamedPipeServerStream(pipe,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        try { await server.WaitForConnectionAsync(lifetime.Token); } catch(OperationCanceledException) { return 0; }
        await using var connection=new MessageConnection(server);
        string session=Guid.NewGuid().ToString(); long lastHeartbeat=Environment.TickCount64;
        Task? pump=null,heartbeat=null;
        int result=4;
        var responses=new Dictionary<string,WireMessage>();
        try
        {
            using var helloTimeout=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); helloTimeout.CancelAfter(3000);
            var hello=await connection.ReadAsync(helloTimeout.Token,MessageCodec.ControlLimit);
            if(hello.Kind!=MessageKind.Hello) throw new InvalidDataException("hello_required");
            await connection.SendAsync(new() {Kind=MessageKind.HelloAck,SessionId=session},lifetime.Token);
            pump=Task.Run(async()=>
            {
                try { await foreach(var e in events.ReadAllAsync(lifetime.Token)) { e.Message.SessionId=session; await connection.SendAsync(e.Message,lifetime.Token); e.Completion?.TrySetResult(); } }
                catch { lifetime.Cancel(); }
            });
            heartbeat=Task.Run(async()=>
            {
                try
                {
                    while(!lifetime.IsCancellationRequested)
                    {
                        await connection.SendAsync(new() {Kind=MessageKind.Heartbeat,SessionId=session},lifetime.Token);
                        await Task.Delay(1000,lifetime.Token);
                        if(Environment.TickCount64-Interlocked.Read(ref lastHeartbeat)>3000) lifetime.Cancel();
                    }
                }
                catch { lifetime.Cancel(); }
            });
            while(!lifetime.IsCancellationRequested)
            {
                var request=await connection.ReadAsync(lifetime.Token,MessageCodec.ControlLimit);
                if(request.SessionId!=session) throw new InvalidDataException("session_mismatch");
                if(request.Kind==MessageKind.Heartbeat) { Interlocked.Exchange(ref lastHeartbeat,Environment.TickCount64); continue; }
                if(request.Kind!=MessageKind.Request) throw new InvalidDataException("request_required");
                if(responses.TryGetValue(request.RequestId,out var cached)) { await connection.SendAsync(cached,lifetime.Token); continue; }
                string error="";
                try
                {
                    switch(request.Method)
                    {
                        case "StartTask": runtime.Start((nint)request.WindowHandle); break;
                        case "Pause": runtime.Pause(); break;
                        case "Resume": runtime.Resume(); break;
                        case "Stop": await runtime.StopAsync(); break;
                        case "Shutdown": await runtime.StopAsync(); break;
                    }
                }
                catch(Exception ex) when(ex is InvalidOperationException or CaptureException) { error=ex.Message; }
                var response=runtime.Snapshot(); response.Kind=MessageKind.Response; response.RequestId=request.RequestId; response.SessionId=session; response.Error=error;
                if(responses.Count==128) responses.Remove(responses.Keys.First());
                responses[request.RequestId]=response;
                var sent=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if(!events.TryWrite((response,sent))) throw new IOException("critical_queue_overflow");
                await sent.Task.WaitAsync(lifetime.Token);
                if(request.Method=="Shutdown") { result=runtime.ExitCode; break; }
            }
        }
        catch(Exception ex) when(ex is IOException or OperationCanceledException or InvalidDataException or MessagePack.MessagePackSerializationException) { Console.Error.WriteLine(ex.Message); }
        finally
        {
            Console.Error.WriteLine($"dropped_events={events.DroppedCount}");
            lifetime.Cancel(); await runtime.StopAsync();
            if(pump!=null) await pump; if(heartbeat!=null) await heartbeat; input.ReleaseAll();
        }
        return shutdown.IsCancellationRequested?0:result;
    }

    private static EmergencyHotkey? TryCreateEmergencyHotkey(Action stop)
    {
        try { return new EmergencyHotkey(stop); }
        catch(Exception ex)
        {
            // Another Worker may own the global F9 hotkey (for example while the App is
            // already running or a stale Worker is still shutting down). Capture/IPC must
            // remain available; the App can still stop this Worker over the pipe.
            Console.Error.WriteLine($"hotkey_unavailable: {ex.Message}");
            return null;
        }
    }
}
