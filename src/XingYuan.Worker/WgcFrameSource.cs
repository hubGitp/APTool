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
internal sealed partial class WgcFrameSource : IFrameSource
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


    public void Dispose()
    {
        Stop();
        // 线程没停下来时不能再动池子：它还在往回填帧
        if (!_orphaned) _pool.Dispose();
    }
}



