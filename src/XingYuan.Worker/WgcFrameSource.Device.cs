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

// 设备、帧池、暂存纹理、客户区几何与清理：全部由采集线程独占使用，
// 只在 TryStart/Stop/Cleanup 这三处与 IPC 线程交接（靠 _captureGate）。
internal sealed partial class WgcFrameSource : IFrameSource
{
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
}
