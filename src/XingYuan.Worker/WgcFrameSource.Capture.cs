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

// 采集线程本身：取帧、几何核对、ROI 回读、打包、发布。
// 这里所有成员只在该线程上跑，唯一的外部可见副作用是 _pool.Publish 与状态字段。
internal sealed partial class WgcFrameSource : IFrameSource
{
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

                // 没有新帧时按“心跳上限”而不是帧间隔睡：1fps 监控档的帧间隔是 1000ms，
                // 确认龄会在 0 与 1000ms 之间跳，越过 400ms 的读帧门槛后任务就“时灵时不灵”（M2 遗留第 1 条）。
                SleepToTick(options.TargetFps, 0, idle: true);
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

    /// <summary>
    /// 睡到下一拍。<paramref name="idle"/> 表示“这一拍没取到新帧”：此时睡眠上限是心跳间隔，
    /// 免得低帧率档把确认心跳也按帧间隔节流成锯齿（见 <see cref="FrameConfirm.IdleIntervalMs"/>）。
    /// 出帧路径仍按帧间隔，行为不变。
    /// </summary>
    private void SleepToTick(int targetFps, double elapsedMs, bool idle = false)
    {
        var frameMs = 1000.0 / Math.Clamp(targetFps, 1, 120);
        var wait = (idle ? FrameConfirm.IdleIntervalMs(frameMs) : frameMs) - elapsedMs;
        if (wait > 1) Thread.Sleep((int)wait);
        else Thread.Sleep(1);
    }
}
