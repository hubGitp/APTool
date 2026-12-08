using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;
using XingYuan.Core.Framework;
using XingYuan.Worker.Capture;
namespace XingYuan.Worker;
public sealed class WgcFrameSource : IFrameSource
{
    private readonly nint hwnd;
    private readonly IDirect3DDevice device;
    private readonly GraphicsCaptureItem item;
    private readonly Direct3D11CaptureFramePool pool;
    private readonly GraphicsCaptureSession session;
    private readonly SemaphoreSlim gate=new(1);
    private readonly FrameBufferPool buffers;
    private readonly CaptureOptions options;
    private Windows.Graphics.SizeInt32 size;
    private long sequence;
    private long lastFrameTicks;
    private bool disposed;
    public WgcFrameSource(nint hwnd, CaptureOptions? options=null)
    {
        this.hwnd=hwnd; this.options=options??new();
        Native.Check(hwnd);
        if(!GraphicsCaptureSession.IsSupported()) throw new CaptureException(CaptureFailure.WgcUnsupported);
        try
        {
            device=WgcInterop.Device(); item=WgcInterop.Item(hwnd); size=item.Size;
            pool=Direct3D11CaptureFramePool.CreateFreeThreaded(device,DirectXPixelFormat.B8G8R8A8UIntNormalized,2,size);
            session=pool.CreateCaptureSession(item); session.IsCursorCaptureEnabled=false; session.StartCapture();
            buffers=new FrameBufferPool(this.options.MaxInFlight);
        }
        catch(Exception ex) { session?.Dispose(); pool?.Dispose(); device?.Dispose(); throw new CaptureException(CaptureFailure.WgcUnsupported,ex.Message,ex); }
    }
    public async Task<Frame> GetFrameAsync(CancellationToken ct=default)
    {
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed,this); Native.Check(hwnd);
            await ThrottleAsync(ct);
            long deadline=Environment.TickCount64+1000;
            while(Environment.TickCount64<deadline)
            {
                ct.ThrowIfCancellationRequested(); Native.Check(hwnd);
                Direct3D11CaptureFrame? frame=null;
                try
                {
                    for(var next=pool.TryGetNextFrame();next!=null;next=pool.TryGetNextFrame()) { frame?.Dispose(); frame=next; }
                    if(frame!=null)
                    {
                        if(frame.ContentSize.Width!=size.Width || frame.ContentSize.Height!=size.Height)
                        { size=frame.ContentSize; frame.Dispose(); frame=null; pool.Recreate(device,DirectXPixelFormat.B8G8R8A8UIntNormalized,2,size); continue; }
                        // 池满时绝不覆盖消费者手里的缓冲：直接丢弃本帧，等下一帧。
                        if(!buffers.TryRent(checked(size.Width*size.Height*4),out var full) || full==null)
                        { await Task.Delay(15,ct); continue; }
                        try
                        {
                            using var bitmap=await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface).AsTask(ct);
                            bitmap.CopyToBuffer(full.Buffer.AsBuffer());
                        }
                        catch { full.Dispose(); throw; }
                        // WGC SystemRelativeTime uses the QueryPerformanceCounter clock.
                        var age=TimeSpan.FromSeconds(System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency)-frame.SystemRelativeTime;
                        if(age<=TimeSpan.FromSeconds(1))
                        {
                            lastFrameTicks=Environment.TickCount64;
                            // ROI 裁剪需要第二块缓冲；拿不到就整帧丢弃，绝不覆盖在途缓冲。
                            if(BuildFrame(full,size.Width,size.Height,++sequence,DateTimeOffset.UtcNow-age) is { } built) return built;
                            await Task.Delay(15,ct); continue;
                        }
                        full.Dispose();
                    }
                }
                finally { frame?.Dispose(); }
                await Task.Delay(15,ct);
            }
            pool.Recreate(device,DirectXPixelFormat.B8G8R8A8UIntNormalized,2,size);
            throw new CaptureException(CaptureFailure.Timeout,"WGC stale; pool rebuilt");
        }
        catch(Exception ex) when(ex is not (CaptureException or OperationCanceledException or ObjectDisposedException)) { throw new CaptureException(CaptureFailure.BackendError,ex.Message,ex); }
        finally { gate.Release(); }
    }
    /// <summary>
    /// 用 <paramref name="full"/> 构造输出帧；无 ROI 时直接移交租约。
    /// 有 ROI 时需要再租一块裁剪缓冲，拿不到则归还 <paramref name="full"/> 并返回 null（调用方丢帧）。
    /// </summary>
    private Frame? BuildFrame(FrameBufferPool.Lease full,int width,int height,long seq,DateTimeOffset ts)
    {
        if(options.Roi is not { } roi) return new Frame(seq,ts,width,height,width*4,full.Buffer){Lease=full};
        int x=Math.Max(0,Math.Min(roi.X,width));
        int y=Math.Max(0,Math.Min(roi.Y,height));
        int w=Math.Max(1,Math.Min(roi.Width,width-x));
        int h=Math.Max(1,Math.Min(roi.Height,height-y));
        if(!buffers.TryRent(checked(w*h*4),out var cropped) || cropped==null) { full.Dispose(); return null; }
        for(int row=0;row<h;row++) Array.Copy(full.Buffer,(y+row)*width*4+x*4,cropped.Buffer,row*w*4,w*4);
        full.Dispose();
        return new Frame(seq,ts,w,h,w*4,cropped.Buffer){Lease=cropped};
    }
    private async Task ThrottleAsync(CancellationToken ct)
    {
        if(options.MaxFps is not { } fps || fps<=0) return;
        long interval=(long)(1000.0/fps);
        long wait=interval-(Environment.TickCount64-lastFrameTicks);
        if(wait>0) await Task.Delay((int)wait,ct);
    }
    public void Dispose()
    { gate.Wait(); try { if(disposed)return; disposed=true; session.Dispose(); pool.Dispose(); device.Dispose(); } finally { gate.Release(); } }
}
