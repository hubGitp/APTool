using System.Diagnostics;
using System.Runtime.InteropServices;
using XingYuan.Core;
using XingYuan.Core.Capture;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Worker.Native;

namespace XingYuan.Worker;

/// <summary>
/// GDI 族采集（BitBlt / ForegroundBitBlt / BitBltRenderFull）：兜底路径。
/// 屏幕拷贝：独占全屏、老系统、WGC 不支持时仍能抓，但被遮挡时抓到遮挡物；PrintWindow 变体被遮挡也能拿到窗口内容。
/// 实现要点（相对 Phase 0 首版的修正）：
/// 1. 用 <c>CreateDIBSection</c> 直接拿到像素指针，不再对“已选入 DC 的位图”调用 GetDIBits（那是未定义行为）；
/// 2. DC 与 DIB 按尺寸缓存，只在窗口客户区变化时重建，消除每帧 30 次的 GDI 对象创建；
/// 3. 像素直接从 DIB 指针读，单次遍历完成 BGRA→BGR24，不再多一次 Marshal 拷贝。
/// </summary>
internal sealed class BitBltFrameSource : IFrameSource
{
    private readonly FramePool _pool = new(3);
    private Thread? _thread;
    private volatile bool _running;
    private nint _hwnd;
    private CaptureOptions _optionsRef = new();
    private volatile bool _paused;
    private RectI _clientRect = RectI.Empty;

    // GDI 缓存：尺寸不变就复用
    private nint _memDc;
    private nint _dib;
    private nint _bits;
    private int _cachedWidth;
    private int _cachedHeight;

    private long _frames;
    private long _dropped;
    private double _copyMs;
    private double _fps;
    private long _lastFpsAt;
    private long _fpsFrames;
    private CaptureFailure _lastFailure = CaptureFailure.None;

    private CaptureMode _mode = CaptureMode.BitBlt;

    public CaptureMode Mode => _mode;

    public RectI ClientRect => _clientRect;

    /// <summary>确认龄（见 <see cref="IFrameSource.FrameConfirmAgeMs"/>）：BitBlt 每轮实采，等于内容帧龄。</summary>
    public double FrameConfirmAgeMs => _pool.ConfirmAgeMs;

    public bool TryStart(nint windowHandle, CaptureOptions options, out CaptureFailure failure)
    {
        _hwnd = windowHandle;
        // 控制器负责把 GDI 族模式归一化后传入；此处防御性兜底为普通 BitBlt。
        _mode = options.Mode is CaptureMode.BitBlt or CaptureMode.ForegroundBitBlt or CaptureMode.BitBltRenderFull
            ? options.Mode
            : CaptureMode.BitBlt;
        Volatile.Write(ref _optionsRef, options);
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

        if (!TryReadClientRect(out _clientRect))
        {
            failure = CaptureFailure.WindowNotFound;
            return false;
        }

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
        ReleaseGdi();
    }

    public bool TryGetLatest(out FrameLease frame) => _pool.TryGetLatest(out frame);

    /// <summary>
    /// 热更新：只换配置引用，采集线程每轮重新读取，不重启线程（否则一次调参丢一段采集）。
    /// </summary>
    public bool ApplyOptions(CaptureOptions options)
    {
        if (!_running) return false;
        if (options.Mode != _mode) return false; // 模式变了要换实现，交给 WorkerHost

        // record 引用赋值是原子的；采集线程每轮从字段重新读，不会读到半新半旧的组合。
        Volatile.Write(ref _optionsRef, options);
        return true;
    }

    public CaptureOptions Options => Volatile.Read(ref _optionsRef);

    public bool IsRunning => _running;

    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (paused)
        {
            // 暂停期间不 publish，帧池里最后一帧会越来越“旧”，任务消费方据此停下来。
            Volatile.Write(ref _fps, 0);
        }
        else
        {
            _fpsFrames = 0;
            _lastFpsAt = Environment.TickCount64;
        }
    }

    public CaptureStats Snapshot() => new(
        _fps,
        Interlocked.Read(ref _frames),
        Interlocked.Read(ref _dropped) + _pool.DroppedFrames,
        Clock.AgeMs(_lastFrameTickAt),
        _copyMs,
        _mode,
        _lastFailure);

    private long _lastFrameTickAt;

    private void CaptureLoop()
    {
        _lastFpsAt = Environment.TickCount64;

        while (_running)
        {
            if (_paused)
            {
                // 暂停期间不出帧；短暂 sleep 让出 CPU（忙等会在游戏侧造成可见卡顿）。
                Thread.Sleep(20);
                _lastFpsAt = Environment.TickCount64;
                _fpsFrames = 0;
                continue;
            }

            var started = Stopwatch.GetTimestamp();
            try
            {
                GrabOnce();
            }
            catch (Exception ex)
            {
                _lastFailure = CaptureFailure.Timeout;
                Debug.WriteLine($"bitblt grab failed: {ex.Message}");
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

            // 每轮读最新配置：TargetFps 热更新立即生效。
            var intervalMs = 1000.0 / Math.Clamp(Volatile.Read(ref _optionsRef).TargetFps, 1, 120);
            var wait = intervalMs - elapsed;
            if (wait > 1)
            {
                Thread.Sleep((int)wait);
            }
        }
    }

    private void GrabOnce()
    {
        // 窗口可能被拖动/改分辨率：每帧校验客户区，变化就重建缓存并更新几何。
        var current = default(RectI);
        if (!TryReadClientRect(out current))
        {
            _lastFailure = CaptureFailure.WindowNotFound;
            return;
        }

        if (current != _clientRect)
        {
            _clientRect = current;
            ReleaseGdi();
        }

        var options = Volatile.Read(ref _optionsRef);
        var region = options.Region ?? new RectI(0, 0, _clientRect.Width, _clientRect.Height);
        var bounds = region.Intersect(new RectI(0, 0, _clientRect.Width, _clientRect.Height));
        if (bounds.IsEmpty)
        {
            _lastFailure = CaptureFailure.GeometryChanged;
            return;
        }

        // 前台变体：窗口不在前台就不出帧（不发布，消费方按帧龄判定画面不新鲜）。
        if (_mode == CaptureMode.ForegroundBitBlt && Win32.GetForegroundWindow() != _hwnd)
        {
            _lastFailure = CaptureFailure.NotForeground;
            return;
        }

        // PrintWindow 变体：窗口自己渲染进内存 DC，被遮挡也能拿到内容。
        if (_mode == CaptureMode.BitBltRenderFull)
        {
            GrabRenderFull(bounds);
            return;
        }

        var width = bounds.Width;
        var height = bounds.Height;
        if (!EnsureGdi(width, height))
        {
            _lastFailure = CaptureFailure.Timeout;
            return;
        }

        nint screenDc = Win32.GetDC(0);
        if (screenDc == 0)
        {
            _lastFailure = CaptureFailure.Timeout;
            return;
        }

        try
        {
            var srcX = _clientRect.X + bounds.X;
            var srcY = _clientRect.Y + bounds.Y;
            if (!Win32.BitBlt(_memDc, 0, 0, width, height, screenDc, srcX, srcY, Win32.SRCCOPY))
            {
                _lastFailure = CaptureFailure.Timeout;
                return;
            }
        }
        finally
        {
            Win32.ReleaseDC(0, screenDc);
        }

        // 直接按 Bgra32 复制整块（DIB 就是这个排布），一次 memcpy，不再逐像素打包。
        // 单帧 1080p 约 8.3MB，memcpy 约 1ms；逐像素转 BGR24 要 ~8ms，且 ROI 读取时 BGR24 每像素
        // 要做三次字节读——实测转速反而更慢，所以采集层就保持 Bgra32。
        var bytes = width * height * 4;
        var target = _pool.Rent(bytes);
        if (target is null)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }

        unsafe
        {
            fixed (byte* destination = target.Pixels)
            {
                Buffer.MemoryCopy((void*)_bits, destination, target.Pixels.Length, bytes);
            }
        }

        // 帧内像素 0,0 对应“客户区原点 + ROI 偏移”；ClientRect 一起偏移，Coordinates 才在 ROI 下也成立。
        var frameRect = new RectI(_clientRect.X + bounds.X, _clientRect.Y + bounds.Y, width, height);
        _pool.Publish(target, new FrameMeta(
            0,
            Clock.NowTicks(),
            frameRect,
            width,
            height,
            width * 4,
            PixelFormat.Bgra32));

        Interlocked.Increment(ref _frames);
        _lastFrameTickAt = Clock.NowTicks();
        _lastFailure = CaptureFailure.None;
    }

    private bool TryReadClientRect(out RectI rect)
    {
        rect = RectI.Empty;
        var native = default(Win32.RECT);
        if (!Win32.IsWindow(_hwnd) || !Win32.GetClientRect(_hwnd, out native)) return false;
        if (native.Width <= 0 || native.Height <= 0) return false;

        var origin = new Win32.POINT { X = 0, Y = 0 };
        if (!Win32.ClientToScreen(_hwnd, ref origin)) return false;
        rect = new RectI(origin.X, origin.Y, native.Width, native.Height);
        return true;
    }

    private bool EnsureGdi(int width, int height)
    {
        if (_memDc != 0 && _cachedWidth == width && _cachedHeight == height) return true;

        ReleaseGdi();

        var info = new Win32.BITMAPINFO
        {
            bmiHeader = new Win32.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<Win32.BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // 自顶向下，与 UI 坐标一致
                biPlanes = 1,
                biBitCount = 32,
                biCompression = Win32.BI_RGB,
                biSizeImage = (uint)(width * height * 4),
            },
            bmiColors = new uint[3],
        };

        var screenDc = Win32.GetDC(0);
        if (screenDc == 0) return false;
        try
        {
            _memDc = Win32.CreateCompatibleDC(screenDc);
            _dib = Win32.CreateDIBSection(_memDc, ref info, Win32.DIB_RGB_COLORS, out _bits, nint.Zero, 0);
        }
        finally
        {
            Win32.ReleaseDC(0, screenDc);
        }

        if (_memDc == 0 || _dib == 0 || _bits == 0)
        {
            ReleaseGdi();
            return false;
        }

        Win32.SelectObject(_memDc, _dib);
        _cachedWidth = width;
        _cachedHeight = height;
        return true;
    }

    private void ReleaseGdi()
    {
        if (_memDc != 0 && _dib != 0)
        {
            Win32.SelectObject(_memDc, 0);
        }

        if (_dib != 0) Win32.DeleteObject(_dib);
        if (_memDc != 0) Win32.DeleteDC(_memDc);
        _dib = 0;
        _memDc = 0;
        _bits = 0;
        _cachedWidth = 0;
        _cachedHeight = 0;
    }

    /// <summary>
    /// PrintWindow(PW_CLIENTONLY|PW_RENDERFULLCONTENT) 路径：窗口自己渲染进内存 DC，
    /// 被遮挡也能拿到内容（兼容性最好），代价是整窗口重绘 + 每帧行拷贝，帧率上限低于屏幕拷贝。
    /// </summary>
    private void GrabRenderFull(RectI bounds)
    {
        if (!EnsureGdi(_clientRect.Width, _clientRect.Height))
        {
            _lastFailure = CaptureFailure.Timeout;
            return;
        }

        if (!PrintWindowNative.PrintWindow(_hwnd, _memDc, PrintWindowNative.PwClientOnly | PrintWindowNative.PwRenderFullContent))
        {
            _lastFailure = CaptureFailure.Timeout;
            return;
        }

        var width = bounds.Width;
        var height = bounds.Height;
        var dstStride = width * 4;
        var fullStride = _clientRect.Width * 4;
        var target = _pool.Rent(dstStride * height);
        if (target is null)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }

        unsafe
        {
            fixed (byte* destination = target.Pixels)
            {
                var source = (byte*)_bits + bounds.Y * fullStride + bounds.X * 4;
                for (var y = 0; y < height; y++)
                {
                    Buffer.MemoryCopy(source + (long)y * fullStride, destination + y * dstStride, dstStride, dstStride);
                }
            }
        }

        // 与屏幕拷贝路径同一坐标约定：帧内 0,0 = 客户区原点 + ROI 偏移。
        var frameRect = new RectI(_clientRect.X + bounds.X, _clientRect.Y + bounds.Y, width, height);
        _pool.Publish(target, new FrameMeta(
            0,
            Clock.NowTicks(),
            frameRect,
            width,
            height,
            dstStride,
            PixelFormat.Bgra32));

        Interlocked.Increment(ref _frames);
        _lastFrameTickAt = Clock.NowTicks();
        _lastFailure = CaptureFailure.None;
    }

    public void Dispose()
    {
        Stop();
        _pool.Dispose();
    }
}

/// <summary>PrintWindow P/Invoke：让窗口把自己重绘进内存 DC（GDI 族 RenderFull 变体专用）。</summary>
internal static class PrintWindowNative
{
    public const uint PwClientOnly = 0x1;
    public const uint PwRenderFullContent = 0x2;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint flags);
}

