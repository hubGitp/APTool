using XingYuan.Core.Framework;
using Xunit;
namespace XingYuan.Tests.Replay;
public class DeterminismTests
{
    private static byte[] Recording()
    { using var s=new MemoryStream(); FrameRecording.Write(s,Enumerable.Range(1,3).Select(i=>new Frame(i,DateTimeOffset.UnixEpoch.AddMilliseconds(i*33),4,4,16,Enumerable.Repeat((byte)i,64).ToArray()))); return s.ToArray(); }
    [Fact] public async Task FiveRunsHaveIdenticalActions()
    {
        var recording=Recording();
        for(int i=0;i<5;i++)
        { using var source=new ReplayFrameSource(new MemoryStream(recording)); var input=new FakeInputBackend(); await MenuReplay.RunAsync(source,input); Assert.Equal(new[]{"key:50","click:2,2","key:1","release"},input.Actions); }
    }
    [Fact] public async Task FailureIncludesFrameAndStepAndReleases()
    {
        using var bytes=new MemoryStream(); FrameRecording.Write(bytes,[new Frame(42,DateTimeOffset.UnixEpoch,1,1,4,[9,0,0,255])]); bytes.Position=0;
        using var source=new ReplayFrameSource(bytes); var input=new FakeInputBackend();
        var ex=await Assert.ThrowsAsync<InvalidDataException>(()=>MenuReplay.RunAsync(source,input)); Assert.Contains("frame:42",ex.Message); Assert.Contains("step:0",ex.Message); Assert.Equal("release",Assert.Single(input.Actions));
    }
    [Fact] public async Task CancellationDoesNotSendInput()
    { using var source=new ReplayFrameSource(new MemoryStream(Recording())); var input=new FakeInputBackend(); using var ct=new CancellationTokenSource(); ct.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>MenuReplay.RunAsync(source,input,ct.Token)); Assert.Empty(input.Actions); }
}
