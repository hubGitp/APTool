using System.Text;
namespace XingYuan.Core.Framework;
public static class FrameRecording
{
    // XYFR v1: magic, version, repeated sequence/ticks/width/height/stride/length/BGRA.
    public static void Write(Stream stream, IEnumerable<Frame> frames)
    {
        using var w = new BinaryWriter(stream,Encoding.UTF8,true); w.Write(0x52465958); w.Write(1);
        foreach(var f in frames) { f.Validate(); w.Write(f.Sequence); w.Write(f.Timestamp.UtcTicks); w.Write(f.Width); w.Write(f.Height); w.Write(f.Stride); w.Write(f.Bgra.Length); w.Write(f.Bgra); }
    }
}
public sealed class ReplayFrameSource : IFrameSource
{
    private readonly BinaryReader reader;
    public ReplayFrameSource(Stream stream)
    { reader=new(stream); if(reader.ReadInt32()!=0x52465958 || reader.ReadInt32()!=1) throw new InvalidDataException("replay_version"); }
    public Task<Frame> GetFrameAsync(CancellationToken ct=default)
    {
        ct.ThrowIfCancellationRequested();
        long seq=reader.ReadInt64(), ticks=reader.ReadInt64(); int width=reader.ReadInt32(), height=reader.ReadInt32(), stride=reader.ReadInt32(), length=reader.ReadInt32();
        if(length<0 || length>128*1024*1024 || (long)stride*height!=length) throw new InvalidDataException("replay_length");
        var bytes=reader.ReadBytes(length); if(bytes.Length!=length) throw new EndOfStreamException();
        var f=new Frame(seq,new DateTimeOffset(ticks,TimeSpan.Zero),width,height,stride,bytes); f.Validate(); return Task.FromResult(f);
    }
    public void Dispose()=>reader.Dispose();
}
public static class MenuReplay
{
    public static async Task RunAsync(IFrameSource source,IInputBackend input,CancellationToken ct=default)
    {
        using var lease=await new InputArbiter(input).AcquireAsync(ct);
        for(int step=0;step<3;step++)
        {
            var f=await source.GetFrameAsync(ct); f.Validate();
            if(f.Bgra[0]!=step+1) throw new InvalidDataException($"step:{step} frame:{f.Sequence}");
            lease.Execute(b=> { if(step==1) b.Click(f.Width/2,f.Height/2); else b.KeyPress(step==0?(ushort)0x32:(ushort)0x01); });
        }
    }
}
