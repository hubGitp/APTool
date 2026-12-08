using System.Runtime.InteropServices;
using XingYuan.Core.Framework;
using XingYuan.Worker.Capture;
namespace XingYuan.Worker;
internal static class Native
{
    [DllImport("user32.dll")] internal static extern bool IsWindow(nint h);
    [DllImport("user32.dll")] internal static extern bool IsIconic(nint h);
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] internal static extern bool GetClientRect(nint h,out Rect r);
    [DllImport("user32.dll")] internal static extern nint GetDC(nint h);
    [DllImport("user32.dll")] internal static extern int ReleaseDC(nint h,nint dc);
    [StructLayout(LayoutKind.Sequential)] internal struct Rect { public int Left,Top,Right,Bottom; }
    internal static Rect Check(nint h)
    {
        if(!IsWindow(h)) throw new CaptureException(CaptureFailure.WindowNotFound);
        if(IsIconic(h)) throw new CaptureException(CaptureFailure.Minimized);
        if(!GetClientRect(h,out var r)||r.Right<=0||r.Bottom<=0) throw new CaptureException(CaptureFailure.GeometryChanged);
        return r;
    }
}
public sealed class BitBltFrameSource : IFrameSource
{
    private readonly nint hwnd;
    private readonly CaptureOptions options;
    private readonly FrameBufferPool buffers;
    private readonly SemaphoreSlim gate=new(1);
    private nint dc,mem,bmp;
    private int bmpWidth,bmpHeight;
    private long sequence;
    private long lastFrameTicks;
    private bool disposed;
    public BitBltFrameSource(nint hwnd, CaptureOptions? options=null)
    {
        this.hwnd=hwnd; this.options=options??new();
        buffers=new FrameBufferPool(this.options.MaxInFlight);
    }
    public async Task<Frame> GetFrameAsync(CancellationToken ct=default)
    {
        await gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            ct.ThrowIfCancellationRequested();
            await ThrottleAsync(ct);
            var r=Native.Check(hwnd);
            var (srcX,srcY,w,h)=ClampRoi(r.Right,r.Bottom);
            EnsureGdi(w,h);
            nint old=SelectObject(mem,bmp);
            try
            {
                if(!BitBlt(mem,0,0,w,h,dc,srcX,srcY,0x00CC0020)) throw new CaptureException(CaptureFailure.BackendError,"BitBlt");
                SelectObject(mem,old); old=0;
                var info=new BitmapInfo { Size=40,Width=w,Height=-h,Planes=1,BitCount=32 };
                // 池满时绝不覆盖消费者手里的缓冲：丢弃本帧，等下一次采集。
                if(!buffers.TryRent(checked(w*h*4),out var lease) || lease==null)
                    throw new CaptureException(CaptureFailure.Timeout,"frame buffer pool exhausted; frame dropped");
                try
                {
                    if(GetDIBits(mem,bmp,0,(uint)h,lease.Buffer,ref info,0)!=h) throw new CaptureException(CaptureFailure.BackendError,"GetDIBits");
                }
                catch { lease.Dispose(); throw; }
                lastFrameTicks=Environment.TickCount64;
                return new Frame(++sequence,DateTimeOffset.UtcNow,w,h,w*4,lease.Buffer){Lease=lease};
            }
            finally { if(old!=0) SelectObject(mem,old); }
        }
        finally { gate.Release(); }
    }
    private (int X,int Y,int W,int H) ClampRoi(int clientW,int clientH)
    {
        if(options.Roi is not { } roi) return (0,0,clientW,clientH);
        int x=Math.Max(0,Math.Min(roi.X,clientW));
        int y=Math.Max(0,Math.Min(roi.Y,clientH));
        int w=Math.Max(1,Math.Min(roi.Width,clientW-x));
        int h=Math.Max(1,Math.Min(roi.Height,clientH-y));
        return (x,y,w,h);
    }
    private void EnsureGdi(int w,int h)
    {
        if(bmp!=0 && bmpWidth==w && bmpHeight==h) return;
        if(dc==0) dc=Native.GetDC(hwnd);
        if(mem==0) mem=CreateCompatibleDC(dc);
        if(bmp!=0) { DeleteObject(bmp); bmp=0; }
        bmp=CreateCompatibleBitmap(dc,w,h); bmpWidth=w; bmpHeight=h;
        if(dc==0||mem==0||bmp==0) throw new CaptureException(CaptureFailure.BackendError,"GDI allocation");
    }
    private async Task ThrottleAsync(CancellationToken ct)
    {
        if(options.MaxFps is not { } fps || fps<=0) return;
        long interval=(long)(1000.0/fps);
        long wait=interval-(Environment.TickCount64-lastFrameTicks);
        if(wait>0) await Task.Delay((int)wait,ct);
    }
    public void Dispose()
    {
        gate.Wait();
        try
        {
            if(disposed) return; disposed=true;
            if(bmp!=0) { DeleteObject(bmp); bmp=0; }
            if(mem!=0) { DeleteDC(mem); mem=0; }
            if(dc!=0) { Native.ReleaseDC(hwnd,dc); dc=0; }
        }
        finally { gate.Release(); }
    }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfo { public uint Size; public int Width,Height; public ushort Planes,BitCount; public uint Compression,SizeImage; public int XPels,YPels; public uint Used,Important; public uint Color; }
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleBitmap(nint dc,int w,int h);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc,nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint d,int x,int y,int w,int h,nint s,int sx,int sy,uint rop);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(nint dc,nint bmp,uint start,uint lines,byte[] bits,ref BitmapInfo info,uint usage);
}
