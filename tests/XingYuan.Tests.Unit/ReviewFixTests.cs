using System.Reflection;
using XingYuan.Core.Framework;
using XingYuan.Worker;
using Xunit;
namespace XingYuan.Tests.Unit;
public class ReviewFixTests
{
    [Fact] public void CaptureInteropHasNativeAbi()
    {
        var type=typeof(WgcInterop).GetNestedType("ICaptureInterop",BindingFlags.NonPublic)!;
        foreach(var method in type.GetMethods())
        {
            Assert.Equal(typeof(int),method.ReturnType);
            Assert.True((method.MethodImplementationFlags & MethodImplAttributes.PreserveSig)!=0);
            var p=method.GetParameters(); Assert.Equal(3,p.Length);
            Assert.Equal(typeof(nint),p[0].ParameterType); Assert.Equal(typeof(Guid).MakeByRefType(),p[1].ParameterType);
            Assert.True(p[2].IsOut); Assert.Equal(typeof(nint).MakeByRefType(),p[2].ParameterType);
        }
    }
    [Fact] public async Task TelemetryOverflowPreservesCriticalMessagesDuringSaturation()
    {
        var q=new BoundedMessageQueue<WireMessage>(3,m=>m);
        WireMessage E(string method)=>new(){Kind=MessageKind.Event,Method=method};
        Assert.True(q.TryWrite(E("task.progress"))); Assert.True(q.TryWrite(E("task.log"))); Assert.True(q.TryWrite(E("task.progress")));
        Assert.True(q.TryWrite(E("task.log"))); Assert.Equal(1,q.DroppedCount);
        Assert.True(q.TryWrite(E("task.state"))); Assert.Equal(2,q.DroppedCount);
        Assert.True(q.TryWrite(E("error"))); Assert.Equal(3,q.DroppedCount);
        Assert.True(q.TryWrite(new(){Kind=MessageKind.Response})); Assert.Equal(4,q.DroppedCount);
        Assert.False(q.TryWrite(E("task.state"))); q.Complete();
        var messages=new List<WireMessage>(); await foreach(var m in q.ReadAllAsync()) messages.Add(m);
        Assert.Equal(new[]{"task.state","error",""},messages.Select(m=>m.Method));
    }
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task LastStepPauseWaitsForResumeOrStop(bool stop)
    {
        var reached=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paused=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int steps=0;
        await using var r=new DemoRuntime(new FakeInputBackend(),true,_=>{},stepDelay:async ct=> { if(++steps==100) { reached.SetResult(); await release.Task.WaitAsync(ct); } },completionPaused:()=>paused.TrySetResult());
        r.Start(0); await reached.Task.WaitAsync(TimeSpan.FromSeconds(3)); r.Pause(); release.SetResult(); await paused.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(TaskState.Paused,r.Snapshot().State); Assert.False(r.Completion.IsCompleted);
        if(stop) await r.StopAsync(); else { r.Resume(); await r.Completion.WaitAsync(TimeSpan.FromSeconds(3)); }
        Assert.Equal(stop?TaskState.Cancelled:TaskState.Completed,r.Snapshot().State); Assert.Equal(0,r.ExitCode);
    }
    [Fact] public async Task StartCaptureFailureSurvivesShutdown()
    {
        await using var r=new DemoRuntime(new FakeInputBackend(),false,_=>{},checkWindow:_=>throw new CaptureException(CaptureFailure.WindowNotFound));
        Assert.Throws<CaptureException>(()=>r.Start(0)); await r.StopAsync(); Assert.Equal(3,r.ExitCode);
    }
    [Fact] public async Task ExpiredLeaseCannotReleaseNewOwnersInput()
    {
        var input=new FakeInputBackend(); var arbiter=new InputArbiter(input);
        var a=await arbiter.AcquireAsync(); a.Dispose(); using var b=await arbiter.AcquireAsync(); b.Execute(i=>i.KeyPress(1));
        int count=input.Actions.Count; a.ReleaseAll(); Assert.False(new ForegroundGuard(()=>false).Check(a)); Assert.Equal(count,input.Actions.Count);
    }
    [Theory] [InlineData(false,8u,10u)] [InlineData(true,9u,11u)]
    public void ExtendedKeyFlagsSurviveRelease(bool extended,uint down,uint up)
    {
        var sent=new List<SendInputBackend.Input>(); using var input=new SendInputBackend(sent.Add);
        input.KeyPress(new ScanKey(0x1d,extended)); Assert.Equal(2,sent.Count);
        Assert.Equal(down,sent[0].Data.Key.Flags); Assert.Equal(up,sent[1].Data.Key.Flags); Assert.Equal(sent[0].Data.Key.Scan,sent[1].Data.Key.Scan);
    }
    [Theory] [InlineData(false,8u,10u)] [InlineData(true,9u,11u)]
    public async Task LeaseExposesExtendedKeysThroughInterface(bool extended,uint down,uint up)
    {
        var sent=new List<SendInputBackend.Input>(); using var input=new SendInputBackend(sent.Add);
        using var lease=await new InputArbiter(input).AcquireAsync();
        lease.Execute(b=>b.KeyPress(0x1d,extended));
        Assert.Equal(2,sent.Count); Assert.Equal(1u,sent[0].Type); Assert.Equal(1u,sent[1].Type);
        Assert.Equal((ushort)0x1d,sent[0].Data.Key.Scan); Assert.Equal((ushort)0x1d,sent[1].Data.Key.Scan);
        Assert.Equal(down,sent[0].Data.Key.Flags); Assert.Equal(up,sent[1].Data.Key.Flags);
        sent.Clear(); lease.Execute(b=>b.KeyPress(0x1d));
        Assert.Equal(2,sent.Count); Assert.Equal(8u,sent[0].Data.Key.Flags); Assert.Equal(10u,sent[1].Data.Key.Flags);
    }
    [Fact] public async Task FakeRecordsExtendedKeysAndPreservesOrdinaryActions()
    {
        var input=new FakeInputBackend(); using var lease=await new InputArbiter(input).AcquireAsync();
        lease.Execute(b=> { b.KeyPress(0x1d); b.KeyPress(0x1d,false); b.KeyPress(0x1d,true); });
        Assert.Equal(new[]{"key:29","key:29","key:29:extended"},input.Actions);
    }
    [Fact] public async Task LegacyBackendUsesDefaultInterfaceFallback()
    {
        var input=new LegacyInput(); using var lease=await new InputArbiter(input).AcquireAsync();
        lease.Execute(b=> { b.KeyPress(1); b.KeyPress(2,false); b.KeyPress(3,true); });
        Assert.Equal(new ushort[]{1,2,3},input.Keys);
    }
    private sealed class LegacyInput:IInputBackend
    {
        public List<ushort> Keys { get; }=[];
        public void KeyPress(ushort code)=>Keys.Add(code);
        public void Click(int x,int y){} public void ReleaseAll(){} public void Dispose(){}
    }
    [Fact] public async Task HotkeyStopFailureIsObserved()
    {
        var backend=new FailingRelease(); var errors=new List<WireMessage>();
        await using var r=new DemoRuntime(backend,true,errors.Add);
        await r.StopFromHotkeyAsync(); Assert.Equal(2,r.ExitCode); Assert.Contains(errors,m=>m.Method=="error"); backend.Fail=false;
    }
    private sealed class FailingRelease:IInputBackend
    {
        public bool Fail=true;
        public void KeyPress(ushort code){} public void Click(int x,int y){} public void Dispose(){}
        public void ReleaseAll() { if(Fail) throw new InvalidOperationException("release failure"); }
    }
}
