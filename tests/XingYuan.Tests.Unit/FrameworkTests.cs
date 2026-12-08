using System.Buffers.Binary;
using XingYuan.Core.Framework;
using Xunit;
namespace XingYuan.Tests.Unit;
public class FrameworkTests
{
    [Fact] public async Task FragmentedPacket()
    {
        var packet=MessageCodec.Encode(new() {Kind=MessageKind.Hello});
        using var stream=new FragmentStream(packet);
        Assert.Equal(MessageKind.Hello,(await MessageCodec.ReadAsync(stream)).Kind);
    }
    [Theory] [InlineData(0)] [InlineData(-1)] [InlineData(16777217)]
    public async Task BadLength(int length)
    { byte[] bytes=new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(bytes,length); await Assert.ThrowsAsync<InvalidDataException>(()=>MessageCodec.ReadAsync(new MemoryStream(bytes))); }
    [Fact] public async Task ControlLimitBeforeAllocation()
    { byte[] bytes=new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(bytes,1048577); await Assert.ThrowsAsync<InvalidDataException>(()=>MessageCodec.ReadAsync(new MemoryStream(bytes),maximum:MessageCodec.ControlLimit)); }
    [Fact] public void VersionAndFieldValidation()
    { Assert.Throws<InvalidDataException>(()=>MessageCodec.Encode(new(){Version=2})); Assert.Throws<InvalidDataException>(()=>MessageCodec.Encode(new(){Kind=(MessageKind)99})); Assert.Throws<InvalidDataException>(()=>MessageCodec.Encode(new(){Kind=MessageKind.Request,RequestId=Guid.NewGuid().ToString(),Method="ExecuteCode"})); }
    [Fact] public async Task TruncatedPayload()
    { var p=MessageCodec.Encode(new()); await Assert.ThrowsAsync<EndOfStreamException>(()=>MessageCodec.ReadAsync(new MemoryStream(p[..^1]))); }
    [Fact] public void StateMachineRejectsInvalidTransitions()
    {
        var s=new TaskStateMachine(); Assert.Throws<InvalidOperationException>(()=>s.Move(TaskState.Running));
        foreach(var state in new[]{TaskState.Starting,TaskState.Running,TaskState.Paused,TaskState.Running,TaskState.Stopping,TaskState.Cancelled,TaskState.Starting,TaskState.Failed}) s.Move(state);
        Assert.Equal(TaskState.Failed,s.State);
    }
    [Fact] public async Task LeaseCancellationReleasesAndRejectsLaterActions()
    {
        var input=new FakeInputBackend(); var arbiter=new InputArbiter(input); using var ct=new CancellationTokenSource();
        using var lease=await arbiter.AcquireAsync(ct.Token); lease.Execute(b=>b.KeyPress(1));
        var second=arbiter.AcquireAsync(); Assert.False(second.IsCompleted); ct.Cancel();
        using var next=await second.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal("release",input.Actions[^1]); Assert.Throws<ObjectDisposedException>(()=>lease.Execute(b=>b.KeyPress(2)));
    }
    [Fact] public async Task ExceptionAndForegroundRelease()
    {
        var input=new FakeInputBackend(); using var lease=await new InputArbiter(input).AcquireAsync();
        Assert.Throws<InvalidOperationException>(()=>lease.Execute(_=>throw new InvalidOperationException()));
        Assert.False(new ForegroundGuard(()=>false).Check(lease)); Assert.Equal(2,input.Actions.Count);
    }
    [Fact] public async Task FallbackMustProduceValidFrame()
    {
        using var c=new CaptureCoordinator(()=>new Broken(CaptureFailure.WgcUnsupported),()=>new Broken(CaptureFailure.CaptureBlack));
        var ex=await Assert.ThrowsAsync<CaptureException>(()=>c.GetFrameAsync());
        Assert.Equal(CaptureFailure.CaptureBlack,ex.Failure); Assert.True(c.UsingFallback); Assert.Equal(2,c.Failures.Count);
    }
    [Fact] public async Task FallbackAndMinimizedSelection()
    {
        using var c=new CaptureCoordinator(()=>new Broken(CaptureFailure.WgcUnsupported),()=>new FakeFrameSource());
        Assert.NotNull(await c.GetFrameAsync()); Assert.True(c.UsingFallback);
        using var m=new CaptureCoordinator(()=>new Broken(CaptureFailure.Minimized),()=>throw new Exception("must not fallback"));
        await Assert.ThrowsAsync<CaptureException>(()=>m.GetFrameAsync()); Assert.False(m.UsingFallback);
    }
    [Fact] public async Task ReplayActionSequence()
    {
        using var bytes=new MemoryStream(); FrameRecording.Write(bytes,Enumerable.Range(1,3).Select(i=>new Frame(i,DateTimeOffset.UnixEpoch,1,1,4,[(byte)i,0,0,255]))); bytes.Position=0;
        using var source=new ReplayFrameSource(bytes); var input=new FakeInputBackend(); await MenuReplay.RunAsync(source,input);
        Assert.Equal(new[]{"key:50","click:0,0","key:1","release"},input.Actions);
    }
    [Fact] public async Task StaleResponseCannotOverwriteEventState()
    {
        string name="XingYuan.StateTest."+Guid.NewGuid(),session=Guid.NewGuid().ToString();
        using var ct=new CancellationTokenSource(5000);
        using var server=new System.IO.Pipes.NamedPipeServerStream(name,System.IO.Pipes.PipeDirection.InOut,1,System.IO.Pipes.PipeTransmissionMode.Byte,System.IO.Pipes.PipeOptions.Asynchronous|System.IO.Pipes.PipeOptions.CurrentUserOnly);
        var peer=Task.Run(async()=>
        {
            await server.WaitForConnectionAsync(ct.Token); await using var wire=new MessageConnection(server);
            await wire.ReadAsync(ct.Token); await wire.SendAsync(new(){Kind=MessageKind.HelloAck,SessionId=session},ct.Token);
            WireMessage request;
            do { request=await wire.ReadAsync(ct.Token); } while(request.Kind==MessageKind.Heartbeat);
            await wire.SendAsync(new(){Kind=MessageKind.Event,State=TaskState.Completed,SessionId=session,Method="task.state"},ct.Token);
            await wire.SendAsync(new(){Kind=MessageKind.Response,State=TaskState.Running,SessionId=session,RequestId=request.RequestId},ct.Token);
            await Task.Delay(Timeout.Infinite,ct.Token);
        });
        await using var client=new WorkerClient(); await client.ConnectAsync(name,ct.Token);
        await client.RequestAsync("QueryState",ct:ct.Token); Assert.Equal(TaskState.Completed,client.State);
        ct.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>peer);
    }
    private sealed class Broken(CaptureFailure failure):IFrameSource
    { public Task<Frame> GetFrameAsync(CancellationToken ct=default)=>throw new CaptureException(failure); public void Dispose(){} }
    private sealed class FragmentStream(byte[] bytes):MemoryStream(bytes)
    { public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken ct=default)=>base.ReadAsync(buffer[..Math.Min(buffer.Length,1)],ct); }
}
