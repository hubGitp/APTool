using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Box = Vortice.Mathematics.Box;
using WinRT;
using XingYuan.Core;
using XingYuan.Core.Capture;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Worker.Native;

namespace XingYuan.Worker;

/// <summary>
/// WGC 主路径采集：窗口被遮挡、切到后台都能拿到画面，且帧从 GPU 纹理出发，
/// 回读只发生在 ROI 上（先 `CopySubresourceRegion` 裁 ROI，再 `Map`），
/// 这是 4K 下能把单帧回读压进 6ms 的唯一办法。
///
/// 线程模型：一个轮询线程按 TargetFps 调 `TryGetNextFrame`，不订阅 FrameArrived。
/// free-threaded 池的回调线程不受我们控制，回调里做回读会把 DWM 的投递线程拖住；
/// 轮询本身就是“到达即取”，帧池积压超过池容量时 WGC 自己会丢旧帧。
/// </summary>
internal sealed class WgcFrameSource : IFrameSource
{
    private readonly FramePool _pool = new(3);
    private readonly object _captureGate = new();

    // 进程级共享的 D3D11 设备与 WinRT 投影包装：WinRT 对象没有 IDisposable，
    // 每个采集源各建一份就等于“切一次模式漏一个设备”，所以做成静态复用。
    private static readonly object DeviceLock = new();
    private static ID3D11Device? s_device;
    private static IDirect3DDevice? s_rtDevice;
    private static bool s_usingWarp;

    private ID3D11Device? _device;
    private IDirect3DDevice? _rtDevice;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _capturePool;
    private GraphicsCaptureSession? _session;
    private ID3D11Texture2D? _staging;
    private int _stagingWidth;
    private int _stagingHeight;
    private PixelFormat _stagingFormat = PixelFormat.Bgr24;

    private Thread? _thread;
    private volatile bool _running;
    private volatile bool _paused;
    private volatile bool _recreateRequested;
    private CaptureOptions _optionsRef = new();
    private volatile bool _usingWarp;

    private nint _hwnd;
    private RectI _clientRect = RectI.Empty;
    private RectI _clientOffset = RectI.Empty;
    private bool _offsetExact;
    private int _poolWidth;
    private int _poolHeight;
    private long _lastRecreateTick;
    private bool _orphaned;

    private string _lastError = string.Empty;
    private CaptureFailure _lastFailure = CaptureFailure.None;

    private long _frames;
    private long _dropped;
    private double _readbackMs;
    private double _packMs;
    private double _fps;
    private int _fpsFrames;
    private long _lastFpsAt;
    private long _lastFrameTickAt;

    public CaptureMode Mode => CaptureMode.Wgc;

    public RectI ClientRect => _clientRect;

    /// <summary>确认龄（见 <see cref="IFrameSource.FrameConfirmAgeMs"/>）：发布即确认，静止画面靠心跳维持。</summary>
    public double FrameConfirmAgeMs => _pool.ConfirmAgeMs;

    public CaptureOptions Options => Volatile.Read(ref _optionsRef);

    public bool IsRunning => _running;

    public bool UsingWarp => _usingWarp;

    /// <summary>客户区偏移是 DWM 精确值还是估算值（false 时点击可能偏几个像素，状态里要能看到）。</summary>
    public bool OffsetExact => _offsetExact;

    public string LastError => _lastError;

    public bool TryStart(nint windowHandle, CaptureOptions options, out CaptureFailure failure)
    {
        _hwnd = windowHandle;
        Volatile.Write(ref _optionsRef, options);
        _lastError = string.Empty;

        if (!Win32.IsWindow(windowHandle))
        {
            failure = CaptureFailure.WindowNotFound;
            _lastError = "window-not-found";
            return false;
        }

        if (Win32.IsIconic(windowHandle))
        {
            failure = CaptureFailure.WindowMinimized;
            _lastError = "window-minimized";
            return false;
        }

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            failure = CaptureFailure.WgcUnsupported;
            _lastError = $"os-too-old:{Environment.OSVersion.Version}";
            return false;
        }

        if (!TryReadClientRect(out _clientRect))
        {
            failure = CaptureFailure.WindowNotFound;
            _lastError = "client-rect-failed";
            return false;
        }

        if (!TryCreateDevice(out var deviceError))
        {
            failure = CaptureFailure.WgcUnsupported;
            _lastError = deviceError;
            return false;
        }

        if (!D3DNative.TryCreateCaptureItem(windowHandle, out var item, out var itemError) || item is not GraphicsCaptureItem captureItem)
        {
            failure = CaptureFailure.WgcUnsupported;
            _lastError = itemError;
            Cleanup();
            return false;
        }

        _item = captureItem;
        var size = captureItem.Size;
        if (size.Width <= 0 || size.Height <= 0)
        {
            failure = CaptureFailure.GeometryChanged;
            _lastError = $"item-size-invalid:{size.Width}x{size.Height}";
            Cleanup();
            return false;
        }

        _poolWidth = size.Width;
        _poolHeight = size.Height;
        if (!TryCreatePool(size.Width, size.Height, out var poolError))
        {
            failure = CaptureFailure.WgcUnsupported;
            _lastError = poolError;
            Cleanup();
            return false;
        }

        // 客户区在抓取画面里的位置：WGC 抓的是整个窗口（含标题栏/边框），
        // 而下游所有 ROI 与点击都按“客户区原点”算，必须裁掉这圈偏移。
        if (!TryComputeClientOffset(out var offsetError))
        {
            failure = CaptureFailure.GeometryChanged;
            _lastError = offsetError;
            Cleanup();
            return false;
        }

        _running = true;
        _lastFpsAt = Environment.TickCount64;
        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "wgc-capture" };
        _thread.Start();
        failure = CaptureFailure.None;
        return true;
    }

    public void Stop()
    {
        _running = false;
        var thread = _thread;
        if (thread is not null && !thread.Join(TimeSpan.FromSeconds(5)))
        {
            // 采集线程可能正卡在 Map/回读里。此时若照常 Cleanup，IPC 线程会释放 device/pool，
            // 而采集线程还握着原生指针继续用 —— 那是必 AV（真机上表现为 Worker 直接消失）。
            // 宁可泄漏一个设备对象（进程退出即回收），也不能释放正在被使用的原生对象。
            _lastError = "capture-thread-stuck";
            _lastFailure = CaptureFailure.Timeout;
            _orphaned = true;
            _thread = null;
            return;
        }

        _thread = null;
        Cleanup();
    }

    public bool TryGetLatest(out FrameLease frame) => _pool.TryGetLatest(out frame);

    public bool ApplyOptions(CaptureOptions options)
    {
        if (!_running) return false;
        if (options.Mode is not (CaptureMode.Wgc or CaptureMode.Auto)) return false; // 模式变了要换实现，交给 WorkerHost

        var previous = Volatile.Read(ref _optionsRef);
        Volatile.Write(ref _optionsRef, options);
        if (previous.FramePoolSize != options.FramePoolSize)
        {
            // 池重建会丢帧，放到采集线程里做，避免和 IPC 线程抢 WGC 对象。
            _recreateRequested = true;
        }

        return true;
    }

    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (paused)
        {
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
        _readbackMs + _packMs,
        CaptureMode.Wgc,
        _lastFailure,
        _readbackMs,
        _packMs);

    // ── 采集线程 ──

    private void CaptureLoop()
    {
        while (_running)
        {
            var options = Volatile.Read(ref _optionsRef);

            if (_paused)
            {
                DrainFrames();
                Thread.Sleep(20);
                _fpsFrames = 0;
                _lastFpsAt = Environment.TickCount64;
                continue;
            }

            if (_recreateRequested) TryRecreatePool(options);

            var started = Stopwatch.GetTimestamp();
            Direct3D11CaptureFrame? frame = null;
            try
            {
                frame = _capturePool?.TryGetNextFrame();
            }
            catch (Exception ex)
            {
                _lastFailure = CaptureFailure.Timeout;
                _lastError = $"try-get-frame:{ex.Message}";
                Thread.Sleep(10);
                continue;
            }

            if (frame is null)
            {
                // 没有新帧（游戏停帧/窗口最小化/被 DWM 节流）：轻睡，别忙等。
                // 但“没有新帧”不等于“看不见”：会话健康、已有一帧、没暂停、客户区没挪没改时，
                // 打一次确认点，让静止画面上的任务还能读帧、点帧（心跳不发布新帧、不动内容时间戳）。
                var geometryChanged = !TryReadClientRect(out var nowRect) || nowRect != _clientRect;
                if (!geometryChanged && _pool.TryGetLatest(out var latest))
                {
                    // 上面比的是“当前客户区 vs 出帧时记下的客户区”，可 ProcessFrame 有几条早退路径
                    // （重建池、几何作废、取不到 staging…）会先把 _clientRect 换成新的却不发布帧。
                    // 那时候池里那张帧还带着旧几何，心跳一确认，任务就会拿旧几何换算点击坐标而点偏，
                    // 而 PreflightInput 比的是新几何——正好放行。所以再拿帧自己的几何核一次。
                    geometryChanged = latest.Meta.ClientRect != nowRect;
                    latest.Dispose();
                }

                if (FrameConfirm.ShouldConfirm(
                        _lastFrameTickAt,
                        Clock.NowTicks(),
                        _paused,
                        _lastFailure == CaptureFailure.None && !_orphaned && _poolWidth > 0,
                        geometryChanged))
                {
                    _pool.ConfirmLatest();
                }

                SleepToTick(options.TargetFps, 0);
                continue;
            }

            try
            {
                ProcessFrame(frame, options);
                Interlocked.Increment(ref _frames);
                _lastFrameTickAt = Clock.NowTicks();
                // _lastFailure 由 ProcessFrame 在真正发布那一行清零：没发布的早退路径不该算“健康”，
                // 否则心跳会确认一张旧帧（见 ProcessFrame 尾部的说明）。
            }
            catch (Exception ex)
            {
                _lastFailure = CaptureFailure.Timeout;
                _lastError = $"process-frame:{ex.Message}";
                Interlocked.Increment(ref _dropped);
                Debug.WriteLine($"wgc frame failed: {ex}");
            }
            finally
            {
                (frame as IDisposable)?.Dispose();
            }

            _fpsFrames++;
            var now = Environment.TickCount64;
            if (now - _lastFpsAt >= 1000)
            {
                Volatile.Write(ref _fps, _fpsFrames * 1000.0 / (now - _lastFpsAt));
                _fpsFrames = 0;
                _lastFpsAt = now;
            }

            SleepToTick(options.TargetFps, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private unsafe void ProcessFrame(Direct3D11CaptureFrame frame, CaptureOptions options)
    {
        var content = frame.ContentSize;
        if (content.Width <= 0 || content.Height <= 0) return;

        // 分辨率/窗口尺寸变化：WGC 规定必须重建池，否则帧被裁剪或尺寸不符。
        if (content.Width != _poolWidth || content.Height != _poolHeight)
        {
            RecreatePool(content.Width, content.Height, options);
            _dropped++;
            return;
        }

        // 客户区几何变了（拖窗口、改分辨率）：重新算偏移，这一帧丢弃。
        if (!TryReadClientRect(out var client) || client != _clientRect)
        {
            _clientRect = client;
            if (!TryComputeClientOffset(out var offsetError))
            {
                _lastError = offsetError;
                _lastFailure = CaptureFailure.GeometryChanged;
                return;
            }

            return; // 本帧的几何信息已作废，下一帧再出
        }

        // 硬校验（评审-1-1 P1-2）：内容尺寸必须“装得下”客户区，且差值只是边框/标题栏的量级。
        // 差得离谱说明抓到的那块画面不是这个客户区（系统缩放 / 代理窗口 / item 与客户区不同源），
        // 按内容尺寸裁出来的帧会整体错位，而错位只表现为“点击莫名偏了”——不响亮失败就会被当成玄学。
        if (!CaptureGeometry.TryCheckContentClient(content.Width, content.Height, _clientRect.Width, _clientRect.Height, out var mismatch))
        {
            _lastError = mismatch;
            _lastFailure = CaptureFailure.GeometryChanged;
            Interlocked.Increment(ref _dropped);
            return;
        }

        var surface = frame.Surface;
        if (surface is null) return;

        if (!D3DNative.TryGetTexturePointer(surface, out var texturePtr, out var textureError))
        {
            _lastError = textureError;
            _lastFailure = CaptureFailure.WgcUnsupported;
            return;
        }

        using var texture = new ID3D11Texture2D(texturePtr);

        var region = options.Region ?? new RectI(0, 0, _clientRect.Width, _clientRect.Height);
        var bounds = region.Intersect(new RectI(0, 0, _clientRect.Width, _clientRect.Height));
        if (bounds.IsEmpty)
        {
            _lastFailure = CaptureFailure.GeometryChanged;
            _lastError = $"region-out-of-client:{region}";
            return;
        }

        var format = options.OutputFormat;
        var bytesPerPixel = format == PixelFormat.Bgr24 ? 3 : 4;
        var required = bounds.Width * bounds.Height * bytesPerPixel;
        var target = _pool.Rent(required);
        if (target is null)
        {
            // 消费方还没放开旧槽，丢这一帧比等待更省——等待会把采集线程拖成瓶颈。
            _dropped++;
            return;
        }

        var readbackStart = Stopwatch.GetTimestamp();
        if (!EnsureStaging(bounds.Width, bounds.Height, format, out var stagingError))
        {
            _pool.Abandon(target);
            _lastError = stagingError;
            _lastFailure = CaptureFailure.WgcUnsupported;
            return;
        }

        var context = _device!.ImmediateContext;
        var box = new Box(
            _clientOffset.X + bounds.X,
            _clientOffset.Y + bounds.Y,
            0,
            _clientOffset.X + bounds.Right,
            _clientOffset.Y + bounds.Bottom,
            1);

        context.CopySubresourceRegion(_staging!, 0, 0, 0, 0, texture, 0, box);
        context.Map(_staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mapped);

        var packStart = Stopwatch.GetTimestamp();
        var readbackDone = Stopwatch.GetTimestamp();
        try
        {
            var source = new ReadOnlySpan<byte>((void*)mapped.DataPointer, (int)(mapped.RowPitch * bounds.Height));
            var destination = target.Pixels.AsSpan();
            var ok = format == PixelFormat.Bgr24
                ? PixelPacker.TryPackBgr24(source, (int)mapped.RowPitch, bounds.Width, bounds.Height, destination)
                : PixelPacker.TryCopyBgra32(source, (int)mapped.RowPitch, bounds.Width, bounds.Height, destination);
            if (!ok)
            {
                _pool.Abandon(target);
                _lastError = "pack-parameters-invalid";
                _lastFailure = CaptureFailure.Timeout;
                return;
            }
        }
        finally
        {
            context.Unmap(_staging!, 0);
        }

        Volatile.Write(ref _readbackMs, Stopwatch.GetElapsedTime(readbackStart, readbackDone).TotalMilliseconds);
        Volatile.Write(ref _packMs, Stopwatch.GetElapsedTime(packStart).TotalMilliseconds);

        // 帧内像素 0,0 对应“客户区原点 + ROI 偏移”，所以 ClientRect 要一起偏移，
        // 这样 Coordinates.FrameToScreen 在任何 ROI 下都成立（BitBlt 同样处理）。
        var frameRect = new RectI(_clientRect.X + bounds.X, _clientRect.Y + bounds.Y, bounds.Width, bounds.Height);
        _pool.Publish(target, new FrameMeta(
            (int)(Interlocked.Read(ref _frames) + 1),
            Clock.NowTicks(),
            frameRect,
            bounds.Width,
            bounds.Height,
            bounds.Width * bytesPerPixel,
            format));

        // 只有真发布了帧才算“上一帧处理成功”。这行原来在调用方无条件执行，于是重建池、几何作废、
        // 取不到 staging 这些“没发布”的早退路径也被当成健康，心跳会去确认一张旧帧（M2 收口深审 P1）。
        _lastFailure = CaptureFailure.None;
    }

    private void DrainFrames()
    {
        try
        {
            for (var i = 0; i < 3; i++)
            {
                var frame = _capturePool?.TryGetNextFrame();
                if (frame is null) break;
                (frame as IDisposable)?.Dispose();
            }
        }
        catch
        {
            // 暂停期间取帧失败不值得报错，恢复后重新开始即可
        }
    }

    private void SleepToTick(int targetFps, double elapsedMs)
    {
        var interval = 1000.0 / Math.Clamp(targetFps, 1, 120);
        var wait = interval - elapsedMs;
        if (wait > 1) Thread.Sleep((int)wait);
        else Thread.Sleep(1);
    }

    // ── 建池 / 重建 / 缓存 ──

    private bool TryCreateDevice(out string error)
    {
        error = string.Empty;
        lock (DeviceLock)
        {
            if (s_device is not null && s_rtDevice is not null)
            {
                // 复用进程级设备：D3D11 设备 + WinRT 投影对象都只在进程内建一次。
                // 每次切模式重建会留下无法显式释放的原生引用（投影对象没有 IDisposable），
                // 实测连切几轮 WS 110MB→389MB；复用它同时也省掉 50–100ms 的设备创建开销。
                _device = s_device;
                _rtDevice = s_rtDevice;
                _usingWarp = s_usingWarp;
                return true;
            }

            try
            {
                _device = Vortice.Direct3D11.D3D11.D3D11CreateDevice(DriverType.Hardware, DeviceCreationFlags.BgraSupport);
                _usingWarp = false;
            }
            catch (Exception ex)
            {
                _usingWarp = true;
                try
                {
                    _device = Vortice.Direct3D11.D3D11.D3D11CreateDevice(DriverType.Warp, DeviceCreationFlags.BgraSupport);
                }
                catch (Exception inner)
                {
                    error = $"d3d11-device-failed:{ex.Message}/{inner.Message}";
                    return false;
                }
            }

            if (_device is null)
            {
                error = "d3d11-device-null";
                return false;
            }

            if (!D3DNative.TryCreateWinRtDevice(_device.NativePointer, out _rtDevice, out var wrapError) || _rtDevice is null)
            {
                error = wrapError;
                _device = null;
                return false;
            }

            s_device = _device;
            s_rtDevice = _rtDevice;
            s_usingWarp = _usingWarp;
            return true;
        }
    }

    private bool TryCreatePool(int width, int height, out string error)
    {
        error = string.Empty;
        try
        {
            var size = new SizeInt32 { Width = width, Height = height };
            _capturePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                _rtDevice!,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                Math.Clamp(Options.FramePoolSize, 2, 4),
                size);
            _session = _capturePool.CreateCaptureSession(_item!);
            _session.IsCursorCaptureEnabled = false; // 鼠标画进帧会让识别与点击自检互相干扰
            TryDisableBorder(_session);
            _session.StartCapture();
            return true;
        }
        catch (Exception ex)
        {
            error = $"frame-pool-failed:{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 试图关掉系统给被采集窗口画的黄色边框（Win11 22H2+ 的 `IsBorderRequired`）。
    /// 这里不直接赋值：`10.0.19041` 的投影里没有这个成员，编译期就没有，只能反射调用；
    /// 反射失败也无所谓——边框只画在屏幕上，不进抓取内容。
    /// </summary>
    private static void TryDisableBorder(GraphicsCaptureSession session)
    {
        try
        {
            var property = session.GetType().GetProperty("IsBorderRequired");
            property?.SetValue(session, false);
        }
        catch
        {
            // 边框画不画不影响采集内容，失败就让它画
        }
    }

    private void TryRecreatePool(CaptureOptions options)
    {
        _recreateRequested = false;
        if (_capturePool is null) return;
        if (Environment.TickCount64 - _lastRecreateTick < 1000) return; // 限流：持续抖动时别每帧都重建

        RecreatePool(_poolWidth, _poolHeight, options);
    }

    private void RecreatePool(int width, int height, CaptureOptions options)
    {
        lock (_captureGate)
        {
            if (_capturePool is null) return;
            _lastRecreateTick = Environment.TickCount64;
            try
            {
                _capturePool.Recreate(
                    _rtDevice!,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    Math.Clamp(options.FramePoolSize, 2, 4),
                    new SizeInt32 { Width = width, Height = height });
                _poolWidth = width;
                _poolHeight = height;
            }
            catch (Exception ex)
            {
                _lastError = $"recreate-failed:{ex.Message}";
                _lastFailure = CaptureFailure.GeometryChanged;
            }
        }
    }

    private bool EnsureStaging(int width, int height, PixelFormat format, out string error)
    {
        error = string.Empty;
        if (_staging is not null && _stagingWidth == width && _stagingHeight == height && _stagingFormat == format)
        {
            return true;
        }

        _staging?.Dispose();
        _staging = null;
        try
        {
            _staging = _device!.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1u,
                ArraySize = 1u,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
            });
            _stagingWidth = width;
            _stagingHeight = height;
            _stagingFormat = format;
            return true;
        }
        catch (Exception ex)
        {
            error = $"staging-texture-failed:{ex.Message}";
            return false;
        }
    }

    private bool TryReadClientRect(out RectI rect)
    {
        rect = RectI.Empty;
        if (!Win32.IsWindow(_hwnd)) return false;
        var native = default(Win32.RECT);
        if (!Win32.GetClientRect(_hwnd, out native) || native.Width <= 0 || native.Height <= 0) return false;
        var origin = new Win32.POINT { X = 0, Y = 0 };
        if (!Win32.ClientToScreen(_hwnd, ref origin)) return false;
        rect = new RectI(origin.X, origin.Y, native.Width, native.Height);
        return true;
    }

    /// <summary>
    /// 算“客户区在抓取画面里的左上角”。首选 DWM 可见边界（它和 WGC 抓的矩形一致）；
    /// DWM 拿不到或尺寸对不上时按“左右边框等宽”估算，并把 exact=false 记进状态，
    /// 让“点击偏几个像素”这件事可被解释，而不是玄学。
    /// </summary>
    private bool TryComputeClientOffset(out string error)
    {
        error = string.Empty;
        // 用“当前帧池的尺寸”而不是 _item.Size：窗口改大小后 item.Size 不变，
        // 而帧的 ContentSize 会变；拿老 item.Size 校验新客户区必然判成越界，采集就永久废掉。
        var size = new RectI(0, 0, _poolWidth, _poolHeight);
        var dwm = default(Win32.RECT);
        var dwmOk = Win32.DwmGetWindowAttribute(_hwnd, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, out dwm, Marshal.SizeOf<Win32.RECT>()) == 0
                    && dwm.Width > 0 && dwm.Height > 0
                    && Math.Abs(dwm.Width - size.Width) <= 2
                    && Math.Abs(dwm.Height - size.Height) <= 2;

        if (dwmOk)
        {
            _clientOffset = new RectI(_clientRect.X - dwm.Left, _clientRect.Y - dwm.Top, size.Width, size.Height);
            _offsetExact = true;
        }
        else
        {
            var dx = (size.Width - _clientRect.Width) / 2;
            var dy = size.Height - _clientRect.Height - dx;
            if (dx < 0 || dy < 0)
            {
                error = $"offset-unresolved:item={size.Width}x{size.Height},client={_clientRect.Width}x{_clientRect.Height}";
                return false;
            }

            _clientOffset = new RectI(dx, dy, size.Width, size.Height);
            _offsetExact = false;
        }

        if (_clientOffset.X < 0 || _clientOffset.Y < 0
            || _clientOffset.X + _clientRect.Width > size.Width
            || _clientOffset.Y + _clientRect.Height > size.Height)
        {
            error = $"client-outside-item:{_clientOffset}+{_clientRect.Width}x{_clientRect.Height}/item {size.Width}x{size.Height}";
            return false;
        }

        return true;
    }

    private void Cleanup()
    {
        lock (_captureGate)
        {
            _session?.Dispose();
            _session = null;
            _capturePool?.Dispose();
            _capturePool = null;
            _staging?.Dispose();
            _staging = null;
            _stagingWidth = 0;
            _stagingHeight = 0;

            // WinRT 投影对象不是 IDisposable，字段置 null 只是丢掉托管引用，原生引用要等 GC 才放。
            // 所以设备与 item 不能每切一次模式就新建：D3D11 设备按进程复用（见 TryCreateDevice），
            // item 只丢引用交给 GC，池/会话/暂存纹理这些 IDisposable 才在这里真正释放。
            _item = null;
        }
    }

    public void Dispose()
    {
        Stop();
        // 线程没停下来时不能再动池子：它还在往回填帧
        if (!_orphaned) _pool.Dispose();
    }
}



