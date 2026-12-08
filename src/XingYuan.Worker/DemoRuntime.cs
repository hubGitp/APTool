using XingYuan.Core.Framework;
using XingYuan.Worker.Capture;
namespace XingYuan.Worker;
internal sealed class DemoRuntime(IInputBackend input,bool fake,Action<WireMessage> emit,string? fakeFailure=null,Func<CancellationToken,Task>? stepDelay=null,Action<nint>? checkWindow=null,string? dataDirectory=null,Action? completionPaused=null) : IAsyncDisposable
{
    private readonly object sync=new();
    private readonly TaskStateMachine machine=new();
    private readonly InputArbiter arbiter=new(input);
    private CancellationTokenSource? cancellation;
    private Task? running;
    private string runId="";
    internal string? DataDirectory { get; } = dataDirectory;
    internal Task Completion => running ?? Task.CompletedTask;
    public int ExitCode { get; private set; }
    public WireMessage Snapshot() { lock(sync) return new() {State=machine.State,RunId=runId}; }
    private void State(TaskState state) { machine.Move(state); emit(new() {Kind=MessageKind.Event,Method="task.state",State=state,RunId=runId}); }
    public void Start(nint hwnd)
    {
        lock(sync)
        {
            if(running is {IsCompleted:false}) throw new InvalidOperationException("task_already_running");
            try { if(!fake) { if(checkWindow!=null) checkWindow(hwnd); else Native.Check(hwnd); } }
            catch(CaptureException) { ExitCode=3; throw; }
            cancellation?.Dispose(); cancellation=new(); runId=Guid.NewGuid().ToString(); State(TaskState.Starting);
            running=Task.Run(()=>RunAsync(hwnd,cancellation.Token));
        }
    }
    private async Task RunAsync(nint hwnd,CancellationToken ct)
    {
        try
        {
            using var lease=await arbiter.AcquireAsync(ct);
            if(fakeFailure=="capture") throw new CaptureException(CaptureFailure.Timeout,"injected fake failure");
            if(fakeFailure=="task") throw new InvalidOperationException("injected fake task failure");
            var captureOptions=new CaptureOptions { MaxFps = 15 };
            using IFrameSource source=fake?new FakeFrameSource():new CaptureCoordinator(()=>new WgcFrameSource(hwnd,captureOptions),()=>new BitBltFrameSource(hwnd,captureOptions));
            var foreground=new ForegroundGuard(()=>fake||Native.GetForegroundWindow()==hwnd);
            lock(sync) { ct.ThrowIfCancellationRequested(); State(TaskState.Running); }
            for(int step=1;step<=100;)
            {
                ct.ThrowIfCancellationRequested();
                lock(sync)
                {
                    if(machine.State==TaskState.Running&&!foreground.Check(lease)) State(TaskState.Paused);
                    if(machine.State==TaskState.Paused) { }
                    else if(machine.State!=TaskState.Running) ct.ThrowIfCancellationRequested();
                }
                if(Snapshot().State==TaskState.Paused) { await Task.Delay(30,ct); continue; }
                var frame=await source.GetFrameAsync(ct);
                try
                {
                    lock(sync)
                    {
                        ct.ThrowIfCancellationRequested();
                        if(machine.State!=TaskState.Running) continue;
                        if(!foreground.Check(lease)) { State(TaskState.Paused); continue; }
                        // Framework demo observes frames and reports steps. Real input is explicit smoke only.
                        if(fake) lease.Execute(b=>b.KeyPress(0x01));
                        emit(new() {Kind=MessageKind.Event,Method="task.progress",State=machine.State,RunId=runId,Progress=step++});
                    }
                }
                finally { frame.Return(); }
                await (stepDelay?.Invoke(ct) ?? Task.Delay(67,ct));
            }
            while(true)
            {
                lock(sync)
                {
                    ct.ThrowIfCancellationRequested();
                    if(machine.State==TaskState.Running) { State(TaskState.Completed); break; }
                    if(machine.State==TaskState.Paused) completionPaused?.Invoke();
                }
                await Task.Delay(30,ct);
            }
        }
        catch(OperationCanceledException) { lock(sync) { if(machine.State!=TaskState.Stopping) State(TaskState.Stopping); State(TaskState.Cancelled); } }
        catch(Exception ex)
        {
            lock(sync) { ExitCode=ex is CaptureException?3:2; State(TaskState.Failed); emit(new() {Kind=MessageKind.Event,Method="error",Error=ex.Message,RunId=runId,State=machine.State}); }
        }
        finally { input.ReleaseAll(); }
    }
    public void Pause() { lock(sync) { if(machine.State!=TaskState.Running) throw new InvalidOperationException("not_running"); input.ReleaseAll(); State(TaskState.Paused); } }
    public void Resume() { lock(sync) { if(machine.State!=TaskState.Paused) throw new InvalidOperationException("not_paused"); State(TaskState.Running); } }
    public async Task StopAsync()
    {
        Task? task;
        lock(sync) { task=running; if(task is {IsCompleted:false} && machine.State is TaskState.Starting or TaskState.Running or TaskState.Paused or TaskState.Stopping) { if(machine.State!=TaskState.Stopping) State(TaskState.Stopping); cancellation!.Cancel(); } input.ReleaseAll(); }
        if(task!=null) await task;
    }
    internal async Task StopFromHotkeyAsync()
    {
        try { await StopAsync(); }
        catch(Exception ex)
        {
            lock(sync) ExitCode=2;
            Console.Error.WriteLine($"hotkey_stop_failed: {ex}");
            emit(new() {Kind=MessageKind.Event,Method="error",Error=ex.Message,State=Snapshot().State});
        }
    }
    public async ValueTask DisposeAsync() { await StopAsync(); cancellation?.Dispose(); }
}

