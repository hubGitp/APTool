using System.Diagnostics;
using System.Runtime.InteropServices;
using XingYuan.Core;
using XingYuan.Core.Capture;
using XingYuan.Core.Frames;
using XingYuan.Worker.Native;

namespace XingYuan.Worker;

/// <summary>
/// GDI BitBlt 采集：兜底路径。
/// 优点：独占全屏、老系统、WGC 不支持时仍能抓；缺点：被遮挡时抓到的是遮挡物，且必须走 CPU 回读。
/// 内部只做“抓一帧 → 转 BGR24 → 发布最新帧”，不做任何识别。
/// </summary>
internal sealed class BitBltFrameSource : IFrameSource
{
    private readonly FramePool _pool = new(3);
    private Thread? _thread;
    private volatile bool _running;
    private nint _hwnd;
    private CaptureOptions _options = new();
    private RectI _clientRect = RectI.Empty;
    private byte[] _scratch = Array.Empty<byte>();

    private long _frames;
    private long _dropped;
    private double _copyMs;
    private double _fps;
    private long _lastFpsAt;
    private long _fpsFrames;
    private CaptureFailure _lastFailure = CaptureFailure.None;

    public CaptureMode Mode => CaptureMode.BitBlt;

    public RectI ClientRect => _clientRect;

    public bool TryStart(nint windowHandle, CaptureOptions options, out CaptureFailure failure)
    {
        _hwnd = windowHandle;
        _options = options;
        if (!Win32.IsWindow(windowHandle))
        {
            failure = CaptureFailure.WindowNotFound;
            return false;
        }

        if (Win32.IsIconic(windowHandle))
        {
            failure = CaptureFailure.WindowMinimized;
            return false;
        }

        var rect = default(Win32.RECT);
        if (!Win32.GetClientRect(windowHandle, out rect) || rect.Width <= 0 || rect.Height <= 0)
        {
            failure = CaptureFailure.WindowNotFound;
            return false;
        }

        var origin = new Win32.POINT { X = 0, Y = 0 };
        Win32.ClientToScreen(windowHandle, ref origin);
        _clientRect = new RectI(origin.X, origin.Y, rect.Width, rect.Height);

        _running = true;
        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "bitblt-capture" };
        _thread.Start();
        failure = CaptureFailure.None;
        return true;
    }

    public void Stop()
    {
        _running = false;
        _thread?.Join(TimeSpan.FromSeconds(2));
        _thread = null;
    }

    public bool TryGetLatest(out FrameLease frame) => _pool.TryGetLatest(out frame);

    public CaptureStats Snapshot() => new(
        _fps,
        Interlocked.Read(ref _frames),
        Interlocked.Read(ref _dropped) + _pool.DroppedFrames,
        0,
        _copyMs,
        CaptureMode.BitBlt,
        _lastFailure);

    private void CaptureLoop()
    {
        var intervalMs = 1000.0 / Math.Clamp(_options.TargetFps, 1, 120);
        _lastFpsAt = Environment.TickCount64;

        while (_running)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                GrabOnce();
            }
            catch (Exception)
            {
                _lastFailure = CaptureFailure.Timeout;
            }

            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            Volatile.Write(ref _copyMs, elapsed);

            _fpsFrames++;
            var now = Environment.TickCount64;
            if (now - _lastFpsAt >= 1000)
            {
                Volatile.Write(ref _fps, _fpsFrames * 1000.0 / (now - _lastFpsAt));
                _fpsFrames = 0;
                _lastFpsAt = now;
            }

            var wait = intervalMs - elapsed;
            if (wait > 1)
            {
                Thread.Sleep((int)wait);
            }
        }
    }

    private void GrabOnce()
    {
        var region = _options.Region ?? new RectI(0, 0, _clientRect.Width, _clientRect.Height);
        var bounds = region.Intersect(new RectI(0, 0, _clientRect.Width, _clientRect.Height));
        if (bounds.IsEmpty)
        {
            _lastFailure = CaptureFailure.GeometryChanged;
            return;
        }

        var width = bounds.Width;
        var height = bounds.Height;
        var required = width * height * 4;
        if (_scratch.Length < required) _scratch = new byte[required];

        nint screenDc = 0;
        nint memDc = 0;
        nint bitmap = 0;
        nint previous = 0;

        try
        {
            screenDc = Win32.GetDC(0);
            memDc = Win32.CreateCompatibleDC(screenDc);
            bitmap = Win32.CreateCompatibleBitmap(screenDc, width, height);
            previous = Win32.SelectObject(memDc, bitmap);

            var srcX = _clientRect.X + bounds.X;
            var srcY = _clientRect.Y + bounds.Y;
            if (!Win32.BitBlt(memDc, 0, 0, width, height, screenDc, srcX, srcY, Win32.SRCCOPY))
            {
                _lastFailure = CaptureFailure.Timeout;
                return;
            }

            var info = new Win32.BITMAPINFO
            {
                bmiHeader = new Win32.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<Win32.BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // 负数 = 自顶向下，和 UI 坐标一致
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = Win32.BI_RGB,
                    biSizeImage = (uint)required,
                },
                bmiColors = new uint[3],
            };

            if (Win32.GetDIBits(memDc, bitmap, 0, (uint)height, _scratch, ref info, 0) == 0)
            {
                _lastFailure = CaptureFailure.Timeout;
                return;
            }

            var target = _pool.Rent(width * height * 3);
            if (target is null)
            {
                Interlocked.Increment(ref _dropped);
                return;
            }

            // BGRA → BGR24。Phase 1 由 GPU 计算着色器完成同一步，省一次 CPU 全程扫描。
            var destination = target.Pixels;
            var src = _scratch;
            var di = 0;
            for (var y = 0; y < height; y++)
            {
                var si = y * width * 4;
                for (var x = 0; x < width; x++)
                {
                    destination[di++] = src[si + 2];
                    destination[di++] = src[si + 1];
                    destination[di++] = src[si];
                    si += 4;
                }
            }

            _pool.Publish(target, new FrameMeta(
                0,
                Environment.TickCount64 * 10_000,
                _clientRect,
                width,
                height,
                width * 3,
                PixelFormat.Bgr24));

            Interlocked.Increment(ref _frames);
            _lastFailure = CaptureFailure.None;
        }
        finally
        {
            if (previous != 0) Win32.SelectObject(memDc, previous);
            if (bitmap != 0) Win32.DeleteObject(bitmap);
            if (memDc != 0) Win32.DeleteObject(memDc);
            if (screenDc != 0) Win32.ReleaseDC(0, screenDc);
        }
    }

    public void Dispose()
    {
        Stop();
        _pool.Dispose();
    }
}

