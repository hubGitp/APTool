using System.Diagnostics;
using System.IO.Pipes;
using XingYuan.Core.Framework;
using Xunit;
[assembly: CollectionBehavior(DisableTestParallelization=true)]
namespace XingYuan.Tests.Integration;
public class WorkerProcessTests
{
    private sealed class Worker : IDisposable
    {
        public string Pipe {get;}="XingYuan.Test."+Guid.NewGuid();
        public Process Process {get;}
        public Worker(string? failure=null)
        {
            string exe=Path.Combine(AppContext.BaseDirectory,"worker","XingYuan.Worker.exe");
            var start=new ProcessStartInfo(exe) {UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true,RedirectStandardOutput=true};
            foreach(var s in new[]{"--fake","--pipe",Pipe,"--data-dir",Path.Combine(AppContext.BaseDirectory,"test-data",Pipe)})start.ArgumentList.Add(s);
            if(failure!=null) { start.ArgumentList.Add("--fake-failure"); start.ArgumentList.Add(failure); }
            Process=Process.Start(start)!;
        }
        public async Task<int> Exit() { await Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12)); return Process.ExitCode; }
        public void Dispose() { if(!Process.HasExited) {Process.Kill(true); Process.WaitForExit();} Process.Dispose(); }
    }
    [Fact] public async Task StartProgressPauseResumeStopShutdown()
    {
        using var w=new Worker(); await using var c=new WorkerClient(); using var timeout=new CancellationTokenSource(10000); await c.ConnectAsync(w.Pipe,timeout.Token);
        Assert.Empty((await c.RequestAsync("StartTask")).Error);
        await foreach(var e in c.Events(timeout.Token)) if(e.Method=="task.progress")break;
        Assert.NotEmpty((await c.RequestAsync("StartTask")).Error);
        Assert.Equal(TaskState.Paused,(await c.RequestAsync("Pause")).State);
        Assert.Equal(TaskState.Paused,(await c.RequestAsync("QueryState")).State);
        Assert.Equal(TaskState.Running,(await c.RequestAsync("Resume")).State);
        Assert.Equal(TaskState.Cancelled,(await c.RequestAsync("Stop")).State);
        await c.RequestAsync("Shutdown"); Assert.Equal(0,await w.Exit());
    }
    [Theory] [InlineData("task",2)] [InlineData("capture",3)]
    public async Task FailureExitCodes(string failure,int expected)
    {
        using var w=new Worker(failure); await using var c=new WorkerClient(); using var ct=new CancellationTokenSource(10000);
        await c.ConnectAsync(w.Pipe,ct.Token); await c.RequestAsync("StartTask");
        await foreach(var e in c.Events(ct.Token)) if(e.Method=="error") break;
        Assert.Equal(TaskState.Failed,(await c.RequestAsync("QueryState")).State);
        await c.RequestAsync("Shutdown"); Assert.Equal(expected,await w.Exit());
    }
    [Fact] public async Task InvalidConfigurationExitsFive()
    { using var w=new Worker("invalid"); Assert.Equal(5,await w.Exit()); }
    [Fact] public async Task ClientDisconnectExitsFour()
    { using var w=new Worker(); var c=new WorkerClient(); await c.ConnectAsync(w.Pipe); await c.RequestAsync("StartTask"); await c.DisposeAsync(); Assert.Equal(4,await w.Exit()); }
    [Fact] public async Task MissingHeartbeatExitsFour()
    {
        using var w=new Worker(); using var p=new NamedPipeClientStream(".",w.Pipe,PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly); await p.ConnectAsync(5000);
        await using var connection=new MessageConnection(p); await connection.SendAsync(new(){Kind=MessageKind.Hello}); var ack=await connection.ReadAsync(); Assert.Equal(MessageKind.HelloAck,ack.Kind);
        Assert.Equal(4,await w.Exit());
    }
    [Fact] public async Task VersionMismatchExitsFour()
    {
        using var w=new Worker(); using var p=new NamedPipeClientStream(".",w.Pipe,PipeDirection.InOut,PipeOptions.Asynchronous); await p.ConnectAsync(5000);
        // Encode using serializer directly to inject an invalid peer version.
        var body=MessagePack.MessagePackSerializer.Serialize(new WireMessage {Version=99}); var header=BitConverter.GetBytes(body.Length);
        await p.WriteAsync(header); await p.WriteAsync(body); Assert.Equal(4,await w.Exit());
    }
}
