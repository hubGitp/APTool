using XingYuan.Core.Capture;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;

namespace XingYuan.Core.Replay;

/// <summary>
/// 回放帧源：把录制里的字节按“录制时的相对时间”重新发出来，帧时间戳用真实时钟，
/// 这样任务的 400ms 帧龄校验、暂停/恢复、等待逻辑全都不用改就能跑在回放上。
///
/// 用完最后一帧后不停止，而是继续以同样的格式重复发最后一帧：任务在尾部还在等画面时
/// 会拿到“新鲜的旧画面”，而不是被 no-frame 直接判死——回放的目的就是复现动作，不是复现超时。
/// </summary>
public sealed class ReplayFrameSource : IFrameSource
{
    private readonly Recording _recording;
    private readonly FramePool _pool = new(3);
    private readonly object _gate = new();

    private Thread? _thread;
    private volatile bool _running;
    private volatile bool _paused;
    private volatile int _publishedIndex;
    private CaptureOptions _options = new() { Mode = CaptureMode.Replay };
    private RectI _clientRect;
    private long _frames;
    private long _lastFrameTick;
    private double _fps;
    private int _fpsFrames;
    private long _lastFpsAt;
    private bool _finished;

    public ReplayFrameSource(Recording recording)
    {
        _recording = recording;
        _clientRect = recording.Meta.ClientRect;
        _options = new CaptureOptions
        {
            Mode = CaptureMode.Replay,
            TargetFps = 30,
            OutputFormat = recording.Meta.Format == nameof(PixelFormat.Bgra32) ? PixelFormat.Bgra32 : PixelFormat.Bgr24,
        };
    }

    public CaptureMode Mode => CaptureMode.Replay;

    public bool IsRunning => _running;

    public bool IsFinished => Volatile.Read(ref _finished);

    /// <summary>已发布到第几帧（任务侧可用它判断“回放追上了”）。</summary>
    public int PublishedIndex => _publishedIndex;

    public int FrameCount => _recording.Frames.Count;

    public IReadOnlyList<RecordedAction> Actions => _recording.Actions;

    public CaptureOptions Options => Volatile.Read(ref _options);

    public RectI ClientRect => _clientRect;

    /// <summary>确认龄（见 <see cref="IFrameSource.FrameConfirmAgeMs"/>）：回放按录制节奏发帧，等于内容帧龄。</summary>
    public double FrameConfirmAgeMs => _pool.ConfirmAgeMs;

    public bool TryStart(nint windowHandle, CaptureOptions options, out CaptureFailure failure)
    {
        failure = CaptureFailure.None;
        if (_recording.Frames.Count == 0)
        {
            failure = CaptureFailure.Timeout;
            return false;
        }

        Volatile.Write(ref _options, options with { Mode = CaptureMode.Replay });
        _running = true;
        _lastFpsAt = Environment.TickCount64;
        _thread = new Thread(Loop) { IsBackground = true, Name = "replay-frames" };
        _thread.Start();
        return true;
    }

    public bool ApplyOptions(CaptureOptions options)
    {
        if (!_running) return false;
        if (options.Mode is not (CaptureMode.Replay or CaptureMode.Auto)) return false;
        Volatile.Write(ref _options, options with { Mode = CaptureMode.Replay });
        return true;
    }

    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (paused) Volatile.Write(ref _fps, 0);
        else
        {
            _fpsFrames = 0;
            _lastFpsAt = Environment.TickCount64;
        }
    }

    public void Stop()
    {
        _running = false;
        _thread?.Join(TimeSpan.FromSeconds(2));
        _thread = null;
        lock (_gate) _pool.Dispose();
    }

    public bool TryGetLatest(out FrameLease frame) => _pool.TryGetLatest(out frame);

    public CaptureStats Snapshot() => new(
        _fps,
        Interlocked.Read(ref _frames),
        0,
        Clock.AgeMs(_lastFrameTick),
        0,
        CaptureMode.Replay,
        CaptureFailure.None);

    private void Loop()
    {
        var frames = _recording.Frames;
        var started = Clock.NowTicks();
        byte[]? cachedPixels = null;
        var cachedIndex = -1;

        while (_running)
        {
            var index = _publishedIndex;
            var source = index < frames.Count ? index : frames.Count - 1;
            if (index >= frames.Count)
            {
                Volatile.Write(ref _finished, true);
                // 尾部：按目标帧率续发最后一帧，保证任务还在等画面时不会因为帧过期而失败
                if (_paused)
                {
                    Thread.Sleep(20);
                    continue;
                }

                if (!PublishFrame(source, ref cachedPixels, ref cachedIndex)) { Thread.Sleep(20); continue; }
                SleepTo(Volatile.Read(ref _options), 0);
                continue;
            }

            var entry = frames[source];
            var dueMs = entry.TimeMs;
            var elapsedMs = Clock.TicksToMs(Clock.NowTicks() - started);
            if (_paused)
            {
                Thread.Sleep(15);
                continue;
            }

            if (elapsedMs < dueMs - 1)
            {
                Thread.Sleep((int)Math.Clamp(dueMs - elapsedMs, 1, 30));
                continue;
            }

            if (!PublishFrame(source, ref cachedPixels, ref cachedIndex))
            {
                Thread.Sleep(10);
                continue;
            }

            _publishedIndex = source + 1;
            _fpsFrames++;
            var now = Environment.TickCount64;
            if (now - _lastFpsAt >= 1000)
            {
                Volatile.Write(ref _fps, _fpsFrames * 1000.0 / (now - _lastFpsAt));
                _fpsFrames = 0;
                _lastFpsAt = now;
            }
        }
    }

    private void SleepTo(CaptureOptions options, double elapsedMs)
    {
        var interval = 1000.0 / Math.Clamp(options.TargetFps, 1, 120);
        var wait = interval - elapsedMs;
        Thread.Sleep(wait > 1 ? (int)wait : 1);
    }

    private bool PublishFrame(int index, ref byte[]? cachedPixels, ref int cachedIndex)
    {
        var entry = _recording.Frames[index];
        var target = _pool.Rent((int)entry.Length);
        if (target is null) return true; // 消费方没放开旧槽：这轮跳过，下一轮再来

        try
        {
            if (cachedPixels is null || cachedIndex != index)
            {
                cachedPixels = _recording.ReadFramePixels(index);
                cachedIndex = index;
            }

            cachedPixels.AsSpan().CopyTo(target.Pixels.AsSpan());
        }
        catch
        {
            _pool.Abandon(target);
            return false;
        }

        var meta = new FrameMeta(
            entry.Sequence,
            Clock.NowTicks(),
            _clientRect,
            entry.Width,
            entry.Height,
            entry.Stride,
            _options.OutputFormat);
        _pool.Publish(target, meta);
        Interlocked.Increment(ref _frames);
        _lastFrameTick = Clock.NowTicks();
        return true;
    }

    public void Dispose()
    {
        Stop();
    }
}
