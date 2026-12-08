using System.IO.Pipes;
using XingYuan.Core.Framework;
using XingYuan.Worker;
using Xunit;
namespace XingYuan.Tests.Unit;
public class ReviewBoundaryTests
{
    [Fact] public async Task SlowClientRetainsStateErrorAndResponse()
    {
        string pipe="XingYuan.Overflow."+Guid.NewGuid(), session=Guid.NewGuid().ToString();
        using var ct=new CancellationTokenSource(5000);
        using var server=new NamedPipeServerStream(pipe,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer=Task.Run(async()=>
        {
            await server.WaitForConnectionAsync(ct.Token); await using var wire=new MessageConnection(server);
            await wire.ReadAsync(ct.Token); await wire.SendAsync(new(){Kind=MessageKind.HelloAck,SessionId=session},ct.Token);
            WireMessage request; do { request=await wire.ReadAsync(ct.Token); } while(request.Kind==MessageKind.Heartbeat);
            for(int i=0;i<300;i++) await wire.SendAsync(new(){Kind=MessageKind.Event,Method=i%2==0?"task.log":"task.progress",SessionId=session,State=TaskState.Running},ct.Token);
            await wire.SendAsync(new(){Kind=MessageKind.Event,Method="task.state",SessionId=session,State=TaskState.Paused},ct.Token);
            await wire.SendAsync(new(){Kind=MessageKind.Event,Method="error",SessionId=session,State=TaskState.Paused,Error="test"},ct.Token);
            await wire.SendAsync(new(){Kind=MessageKind.Response,RequestId=request.RequestId,SessionId=session},ct.Token);
            await done.Task.WaitAsync(ct.Token);
        });
        await using var client=new WorkerClient(); await client.ConnectAsync(pipe,ct.Token);
        await client.RequestAsync("QueryState",ct:ct.Token);
        Assert.Equal(TaskState.Paused,client.State); Assert.Equal(46,client.DroppedEvents);
        var methods=new List<string>();
        await foreach(var e in client.Events(ct.Token)) { methods.Add(e.Method); if(e.Method=="error") break; }
        Assert.Contains("task.state",methods); Assert.Equal("error",methods[^1]); done.SetResult(); await peer;
    }
    [Fact] public async Task DataDirectoryProbeIsIsolatedAndDefaultFailureIsNonfatal()
    {
        string root=Path.Combine(AppContext.BaseDirectory,"data-probe-"+Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            string path=Path.Combine(root,"explicit"); Assert.Equal(path,WorkerDataDirectory.Prepare(path)); Assert.Empty(Directory.GetFiles(path));
            await using var runtime=new DemoRuntime(new FakeInputBackend(),true,_=>{},dataDirectory:path); Assert.Equal(path,runtime.DataDirectory);
            string blocked=Path.Combine(root,"file"); File.WriteAllText(blocked,"");
            Assert.Null(WorkerDataDirectory.Prepare(null,blocked)); Assert.ThrowsAny<IOException>(()=>WorkerDataDirectory.Prepare(blocked));
        }
        finally { Directory.Delete(root,true); }
    }
}
