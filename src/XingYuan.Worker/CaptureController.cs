using System.Text.Json.Nodes;
using XingYuan.Core;
using XingYuan.Core.Capture;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Ipc;
using XingYuan.Core.Logging;
using XingYuan.Core.Replay;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

namespace XingYuan.Worker;

/// <summary>
/// 采集生命周期：建源（WGC 优先、失败降级 BitBlt）、配置热更新、暂停、降级与宽高比记录。
///
/// 它不持有采集源字段，换源一律走 <see cref="CaptureSwitcher"/>；
/// 这样“回放要换帧源”不必再自己 Teardown + 赋值（那是 0-8 现象 C 的根因）。
/// </summary>
internal sealed class CaptureController
{
    private readonly AgentLog _log;
    private readonly CaptureSwitcher _switcher;
    private readonly WorkerState _state;
    private readonly PauseToken _pause;

    private string _fallback = string.Empty;
    private bool _usingWarp;

    public CaptureController(AgentLog log, CaptureSwitcher switcher, WorkerState state, PauseToken pause)
    {
        _log = log;
        _switcher = switcher;
        _state = state;
        _pause = pause;
    }

    /// <summary>
    /// 观察会话（1-2）。由宿主注入，采集起停时同步起停：
    /// 观察线程必须在帧源被 Dispose <b>之前</b>停下来，否则它会 poll 到已释放对象。
    /// 为空表示没接（单测/回放路径），采集行为一字不变。
    /// </summary>
    public ObserveHost? Observe { get; set; }

    /// <summary>最近一次降级原因（WGC 不可用时的原因串）。空表示没降级。</summary>
    public string Fallback => _fallback;

    /// <summary>当前采集源（只读用途：预览、诊断、采样都从这里拿）。</summary>
    public IFrameSource Current => _switcher.Current;

    /// <summary>
    /// 按“当前配置 + 命令里的补丁”算出采集配置。复用 CaptureConfig 校验，
    /// 这样 StartTask 和 SetConfig 对非法值的行为完全一致。
    /// </summary>
    public bool TryBuildOptions(WireMessage command, out CaptureOptions options, out string error)
    {
        var patch = new JsonObject();
        foreach (var key in new[] { "targetFps", "captureMode", "outputFormat", "framePoolSize" })
        {
            if (command.Data?[key] is { } node) patch[key] = node.DeepClone();
        }

        return CaptureConfig.TryApply(patch, _switcher.Current.Options, out options, out error);
    }

    /// <summary>
    /// 建采集源：WGC 优先，失败自动降级 BitBlt（原因存 <see cref="Fallback"/> 并回给调用方）。
    /// 任何一步失败都不会留下半个采集线程——先 Dispose 再换实现。
    /// </summary>
    public bool StartCapture(nint handle, CaptureOptions desired, out string reason)
    {
        // 观察线程必须先停：它读的是旧帧源，_switcher.Teardown() 会 Dispose 掉那个对象。
        Observe?.Stop();
        _switcher.Teardown();
        reason = "ok";
        _fallback = string.Empty;
        _usingWarp = false;

        if (desired.Mode is CaptureMode.Wgc or CaptureMode.Auto)
        {
            var wgc = new WgcFrameSource();
            try
            {
                if (wgc.TryStart(handle, desired with { Mode = CaptureMode.Wgc }, out var wgcFailure))
                {
                    _switcher.Swap(wgc);
                    _usingWarp = wgc.UsingWarp;
                    _log.Info($"capture started: WGC fps={desired.TargetFps}{(wgc.UsingWarp ? " (WARP 软件设备)" : string.Empty)}");
                    Observe?.Start(handle);
                    return true;
                }

                _fallback = $"wgc-failed:{wgcFailure}:{wgc.LastError}";
            }
            catch (Exception ex)
            {
                // WinRT 投影（FromAbi/激活）可能抛异常：这属于“WGC 不可用”，不是 Worker 致命错误，
                // 捕获在这里才不会把整条管道服务带走。
                _fallback = $"wgc-threw:{ex.GetType().Name}:{ex.Message}";
            }

            _log.Warn($"WGC 不可用（{_fallback}），回退 BitBlt");
            wgc.Dispose();
            if (desired.Mode == CaptureMode.Wgc)
            {
                reason = _fallback; // 显式要求 WGC 却降级了：调用方必须知道原因
            }
        }

        var bitblt = new BitBltFrameSource();
        try
        {
            // 保留显式选中的 GDI 变体（ForegroundBitBlt / BitBltRenderFull）；
            // WGC / Auto 降级兜底仍用普通 BitBlt（行为与旧版本一致）。
            var gdiMode = desired.Mode is CaptureMode.ForegroundBitBlt or CaptureMode.BitBltRenderFull
                ? desired.Mode
                : CaptureMode.BitBlt;
            if (bitblt.TryStart(handle, desired with { Mode = gdiMode }, out var fallbackFailure))
            {
                _switcher.Swap(bitblt);
                _log.Info($"capture started: {gdiMode} fps={desired.TargetFps}");
                Observe?.Start(handle);
                return true;
            }

            reason = $"capture-failed:{fallbackFailure}";
        }
        catch (Exception ex)
        {
            reason = $"capture-threw:{ex.GetType().Name}:{ex.Message}";
        }

        bitblt.Dispose();
        // 留一个可查询的空实现，免得后续 QueryState 碰到已释放对象
        _switcher.Teardown();
        return false;
    }

    /// <summary>
    /// 比较「配置想要的模式」与「实现正在用的模式」是否等价：同名，或任一侧是 Auto
    /// （Auto 的具体实现由本类决定，不该触发重建）。GDI 族三个变体互不等价——切换必须重建。
    /// </summary>
    private static bool ModeEquivalent(CaptureMode requested, CaptureMode actual) =>
        requested == actual || requested == CaptureMode.Auto || actual == CaptureMode.Auto;

    /// <summary>停采集并换成空实现（Stop / Shutdown 用）。观察线程先停。</summary>
    public void Teardown()
    {
        Observe?.Stop();
        _switcher.Teardown();
    }

    /// <summary>
    /// 配置热更新：校验 → （模式变了就重启采集）→ 否则原地热更。非法值必须拒绝（回明确错误名），
    /// 不能“看起来成功其实没生效”；显式要 WGC 却降级 BitBlt 时，原因必须回在回包里（不静默）。
    /// </summary>
    public WireMessage SetConfig(WireMessage command, nint gameHandle)
    {
        // 回放进行中拒绝改配置：SetConfig 会重建采集源，把回放帧源换掉。
        // 不能只看 state==replaying：Pause 会改成 paused，暂停中的回放同样不能换源。
        if (_state.Is(WorkerState.Replaying) || _switcher.Current is ReplayFrameSource)
        {
            return WireMessage.Reply(command.RequestId, false, "replay-active");
        }

        var current = _switcher.Current;
        if (!CaptureConfig.TryApply(command.Data, current.Options, out var next, out var error))
        {
            _log.Warn($"SetConfig rejected: {error}");
            return WireMessage.Reply(command.RequestId, false, $"config-invalid:{error}");
        }

        if (!current.IsRunning)
        {
            return WireMessage.Reply(command.RequestId, false, "config-apply-failed:capture-not-running");
        }

        // 区域必须与当前客户区真的有交集：否则采集每帧都是空的，现场很难判断是配置错了还是采集坏了。
        if (next.Region is { } region)
        {
            var client = current.ClientRect;
            var visible = region.Intersect(new RectI(0, 0, client.Width, client.Height));
            if (visible.IsEmpty)
            {
                _log.Warn($"SetConfig rejected: region {region} 与客户区 {client} 没有交集");
                return WireMessage.Reply(command.RequestId, false, "config-invalid:region-out-of-client");
            }
        }

        // Auto 与任何已运行的具体实现等价；否则每次带 Auto 的 SetConfig 都会白拆一次采集（掉帧 + 重建 GPU 池）。
        // Auto 与任何已运行的具体实现等价（否则每次带 Auto 的 SetConfig 都会白拆一次采集）；
        // GDI 族三个变体互不等价——切换必须走上面的重建路径。
        if (!ModeEquivalent(next.Mode, current.Mode))
        {
            // 采集模式是“实现级”的：换模式必须重建采集源，不是改个字段就行。
            if (!StartCapture(gameHandle, next, out var restartReason))
            {
                return WireMessage.Reply(command.RequestId, false, $"config-apply-failed:{restartReason}");
            }
        }
        else if (!current.ApplyOptions(next with { Mode = current.Mode }))
        {
            if (!StartCapture(gameHandle, next, out var restartReason))
            {
                return WireMessage.Reply(command.RequestId, false, $"config-apply-failed:{restartReason}");
            }
        }

        var applied = _switcher.Current;
        _log.Info($"config applied: fps={applied.Options.TargetFps} mode={applied.Mode} format={applied.Options.OutputFormat} pool={applied.Options.FramePoolSize} region={(applied.Options.Region is null ? "full" : applied.Options.Region.ToString())}");
        return WireMessage.Reply(command.RequestId, true, null, new JsonObject
        {
            ["targetFps"] = applied.Options.TargetFps,
            ["captureMode"] = applied.Mode.ToString(),
            ["captureFallback"] = _fallback,
            ["outputFormat"] = applied.Options.OutputFormat.ToString(),
            ["framePoolSize"] = applied.Options.FramePoolSize,
            ["region"] = applied.Options.Region is null ? null : $"{applied.Options.Region.Value.X},{applied.Options.Region.Value.Y},{applied.Options.Region.Value.Width},{applied.Options.Region.Value.Height}",
        });
    }

    /// <summary>当前帧的“体检回执”：几何、格式、帧龄与 ROI 通道均值。像素级验收靠它，不靠截图。</summary>
    public WireMessage Preview(WireMessage command)
    {
        if (!_switcher.Current.TryGetLatest(out var lease))
        {
            return WireMessage.Reply(command.RequestId, false, "no-frame");
        }

        using (lease)
        {
            var meta = lease.Meta;
            var (b, g, r) = PixelPacker.AverageBgr(lease.Span, meta.Width, meta.Height, meta.Stride, meta.BytesPerPixel);
            return WireMessage.Reply(command.RequestId, true, null, new JsonObject
            {
                ["width"] = meta.Width,
                ["height"] = meta.Height,
                ["format"] = meta.Format.ToString(),
                ["seq"] = meta.Sequence,
                ["ageMs"] = Math.Round(Clock.AgeMs(meta.TimestampTicks), 1),
                ["frameConfirmAgeMs"] = AgeOrNull(_switcher.Current.FrameConfirmAgeMs),
                ["b"] = Math.Round(b, 1),
                ["g"] = Math.Round(g, 1),
                ["r"] = Math.Round(r, 1),
                ["clientRect"] = meta.ClientRect.ToString(),
                ["captureMode"] = _switcher.Current.Mode.ToString(),
            });
        }
    }

    /// <summary>暂停/恢复采集（Pause / Resume 命令）。任务级暂停闸门与采集暂停要一起动。</summary>
    /// <param name="hasRunningTask">
    /// Resume 时是否还有任务在跑。暂停期间任务可能已经自己收工（收尾时闸门还按着，状态停在 paused），
    /// 这时再写 running 就成了“没有任务却在运行”，之后 StartTask 的 idle→starting 永远失败（界面计划第十节第一条）。
    /// </param>
    public WireMessage SetPaused(bool paused, WireMessage command, bool hasRunningTask = true)
    {
        if (!_switcher.Current.IsRunning)
        {
            return WireMessage.Reply(command.RequestId, false, "capture-not-running");
        }

        if (paused)
        {
            _pause.Pause();
            _switcher.Current.SetPaused(true);
            _state.Set(WorkerState.Paused);
        }
        else
        {
            _pause.Resume();
            _switcher.Current.SetPaused(false);
            // 有任务在跑才回 running：写成 idle 会让运行中的任务与状态自相矛盾，
            // 还能让 StartTask 的 idle→starting 迁移成功，在运行中再起任务拆掉采集源。
            // 没有任务就落回 idle：暂停中收工的任务已经把状态留在 paused，这里必须把它放回空闲。
            _state.Set(_pause.IsPaused
                ? WorkerState.Paused
                : hasRunningTask ? WorkerState.Running : WorkerState.Idle);
        }

        _log.Info($"{(paused ? "paused" : "resumed")} by request");
        return WireMessage.Reply(command.RequestId, true, null, new JsonObject { ["state"] = _state.Value });
    }

    /// <summary>
    /// 宽高比自检：所有 ROI 都按 16:9 参考系写死，非 16:9 时“识别框对、点击偏”。
    /// 目前只告警（采集冒烟不需要 ROI），带 ROI 的业务任务上线时改成硬拒绝。
    /// </summary>
    public RectI CheckAspect()
    {
        var started = _switcher.Current.ClientRect;
        if (!Coordinates.IsStandardAspect(started.Width, started.Height))
        {
            _log.Warn($"客户端非 16:9（{started.Width}x{started.Height}），按 1080p 写死的 ROI 会失准，请切 1920x1080/2560x1440 全屏或窗口化 16:9");
        }

        return started;
    }

    /// <summary>停止路径：解开暂停闸门并停采集（Stop / F10 共用）。</summary>
    public void StopForShutdown()
    {
        // 观察线程先停：它每 100ms 会 poll 一次帧源，采集停掉后帧源即将释放。
        Observe?.Stop();
        // 停止必须同时解开暂停闸门：否则挂起在 WaitIfPausedAsync 的任务只能靠取消解围，
        // 而下次 StartTask 复用的是同一个闸门，会一直停在“暂停中”。
        _pause.Resume();
        var frames = _switcher.Current;
        frames.SetPaused(false);
        frames.Stop();
    }

    /// <summary>采集相关的状态字段（QueryState / 诊断包 state.json 用）。</summary>
    public JsonObject Describe()
    {
        var frames = _switcher.Current;
        var stats = frames.Snapshot();
        return new JsonObject
        {
            ["fps"] = Math.Round(stats.Fps, 1),
            ["dropped"] = stats.DroppedFrames,
            ["totalFrames"] = stats.TotalFrames,
            ["captureMode"] = stats.Mode.ToString(),
            ["captureFallback"] = _fallback,
            ["captureError"] = frames is WgcFrameSource wgc ? wgc.LastError : string.Empty,
            ["device"] = _usingWarp ? "warp" : "hardware",
            ["frameConfirmAgeMs"] = AgeOrNull(frames.FrameConfirmAgeMs),
            ["copyMs"] = Math.Round(stats.CopyMs, 2),
            ["readbackMs"] = Math.Round(stats.ReadbackMs, 2),
            ["packMs"] = Math.Round(stats.PackMs, 2),
            ["aspectOk"] = Coordinates.IsStandardAspect(frames.ClientRect.Width, frames.ClientRect.Height),
            ["frameSize"] = $"{frames.ClientRect.Width}x{frames.ClientRect.Height}",
            ["targetFps"] = frames.Options.TargetFps,
            ["outputFormat"] = frames.Options.OutputFormat.ToString(),
            ["framePoolSize"] = frames.Options.FramePoolSize,
            ["region"] = frames.Options.Region is null ? null : frames.Options.Region.Value.ToString(),
            ["frameSourceGeneration"] = _switcher.Generation,
        };
    }

    /// <summary>
    /// 「从未有过帧」的 +∞ 落成 JSON <c>null</c>。JSON 数字表达不了 ∞，一个 ∞ 会让整条回包写不出去、
    /// 服务端只能关连接（1-9 门禁实测：采集启动前问一次 QueryState 就断连）。
    /// 语义保持「还没有过」，不用有限大数冒充「很久以前」——那会让诊断看错。
    /// </summary>
    private static double? AgeOrNull(double ms, int digits = 1)
        => double.IsFinite(ms) ? Math.Round(ms, digits) : null;
}
