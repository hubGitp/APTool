using System.Text.Json.Nodes;
using XingYuan.Core.Capture;
using XingYuan.Core.Tasks;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Localization;
using XingYuan.Core.Logging;
using XingYuan.Core.Vision;

namespace XingYuan.Worker.Localization;

/// <summary>消费最新的场景帧。计算独占一条后台任务，不占用观察线程，也不缓存帧租约。</summary>
internal sealed class LocatorHost : IDisposable
{
    public const int FreshMs = 300;

    private readonly AgentLog _log;
    private readonly MinimapLocator? _locator;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _signal = new(0, 1);

    /// <summary>
    /// 单槽交接：只留最新一帧。不用 Channel 的 DropOldest——它的丢弃没有回调，
    /// 谁哪天往里塞了带租约的东西就会静默漏租约；这里槽里只有一个 Work（源+序号+代次），
    /// 被覆盖的那一帧直接消失，没有资源要释放（P2-02）。
    /// </summary>
    private Work? _pending;

    private readonly Task? _worker;
    private PositionSnapshot _latest = PositionSnapshot.Unknown;
    private IFrameSource? _source;
    private int _generation;
    private int _sequence;
    private string _lastReason;
    private long _frames;
    private int _lastSubmitted = -1;
    private int _failedSequence = -1;
    private int _failedGeneration = -1;

    private readonly record struct Work(IFrameSource Source, int Sequence, int Generation);

    private LocatorHost(MinimapLocator? locator, AgentLog log, string reason = "")
    {
        _locator = locator;
        _log = log;
        _lastReason = reason;
        if (locator is not null) _worker = Task.Run(ConsumeAsync);
    }

    public bool Available => _locator is not null;

    public void Submit(IFrameSource source, SceneObservation scene)
    {
        if (!Available) return;
        if (!source.IsRunning || source.Mode == CaptureMode.Replay || source.Options.Region is not null
            || scene.Scene != SceneId.World || !scene.Stable || source.FrameConfirmAgeMs > FreshMs)
        {
            Reset();
            return;
        }

        lock (_gate)
        {
            if (!ReferenceEquals(_source, source))
            {
                _latest = PositionSnapshot.Unknown;
                _generation++;
                _source = source;
                _failedSequence = -1;
                _failedGeneration = -1;
            }

            // 同一帧不重复排队：观察线程因为别的原因再看一眼同一帧时，不该再算一遍（P2-03）。
            if (scene.Sequence == _lastSubmitted) return;
            _lastSubmitted = scene.Sequence;

            _pending = new Work(source, scene.Sequence, _generation);
            if (_signal.CurrentCount == 0) _signal.Release();
        }
    }

    private async Task ConsumeAsync()
    {
        var generation = -1;
        while (!_stop.IsCancellationRequested)
        {
            Work work;
            try
            {
                await _signal.WaitAsync(_stop.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    if (_pending is not { } pending) continue;
                    work = pending;
                    _pending = null;

                    if (work.Generation != _generation) continue;

                    // 同一帧已经算失败过就不再算一遍：定位一次几十毫秒，重复失败只白烧 CPU（P2-03）。
                    if (work.Sequence == _failedSequence && work.Generation == _failedGeneration) continue;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {

                if (generation != work.Generation)
                {
                    _locator!.Reset();
                    generation = work.Generation;
                }

                if (!work.Source.TryGetLatest(out var lease)) continue;
                using (lease)
                {
                    if (lease.Meta.Sequence != work.Sequence || work.Source.FrameConfirmAgeMs > FreshMs) continue;
                    var result = _locator!.Locate(lease.Buffer, SceneId.World, Clock.NowTicks(), _stop.Token);
                    lock (_gate)
                    {
                        if (_generation != work.Generation) continue;
                        _frames++;
                        _sequence = lease.Meta.Sequence;
                        _latest = result.Ok ? result.Position : PositionSnapshot.Unknown;
                        _lastReason = LocatorReasons.Base(result.Reason);
                        if (result.Ok)
                        {
                            _failedSequence = -1;
                            _failedGeneration = -1;
                        }
                        else
                        {
                            // 记下这一帧算过且失败：同一帧再提交时不重算（P2-03）。
                            _failedSequence = work.Sequence;
                            _failedGeneration = work.Generation;
                        }
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                // 旧源已被换下。换源时递增代次，计算中的旧结果也不能发布。
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    if (_generation != work.Generation) continue;
                    _latest = PositionSnapshot.Unknown;
                    _lastReason = "locator-error";
                }
                _log.Warn($"定位失败：{ex.GetType().Name}");
            }
        }
    }

    public bool TryPosition(out PositionSnapshot snapshot, long nowTicks)
    {
        lock (_gate)
        {
            snapshot = PositionSnapshot.Unknown;
            if (!_latest.IsReliable || _source is not { IsRunning: true } source
                || source.FrameConfirmAgeMs > FreshMs) return false;

            if (!_latest.IsFresh(nowTicks))
            {
                if (!source.TryGetLatest(out var lease)) return false;
                using (lease)
                {
                    if (lease.Meta.Sequence != _sequence || lease.Meta.TimestampTicks != _latest.TimestampTicks) return false;
                }
            }

            snapshot = _latest;
            return true;
        }
    }

    public void Reset()
    {
        if (!Available) return;
        lock (_gate)
        {
            if (_source is null) return;
            _source = null;
            _generation++;
            _latest = PositionSnapshot.Unknown;
            _lastReason = LocatorReasons.NotInScene;
            _lastSubmitted = -1;
            _failedSequence = -1;
            _failedGeneration = -1;
        }
    }

    public JsonObject Describe()
    {
        var now = Clock.NowTicks();
        lock (_gate)
        {
            var usable = TryPosition(out var position, now);
            var stats = _locator?.Stats;
            return new JsonObject
            {
                ["positionAvailable"] = Available,
                ["positionX"] = usable ? Math.Round(position.WorldX, 3) : null,
                ["positionZ"] = usable ? Math.Round(position.WorldZ, 3) : null,
                ["positionFacing"] = position.FacingAvailable ? Math.Round(position.FacingDegrees, 2) : null,
                ["positionFacingAvailable"] = position.FacingAvailable,
                ["positionScene"] = position.Scene,
                ["positionMapId"] = position.MapId,
                ["positionConfidence"] = Math.Round(position.Confidence, 3),
                ["positionFresh"] = usable,
                ["positionAgeMs"] = usable ? Math.Round(Clock.TicksToMs(now - position.TimestampTicks), 1) : -1,
                ["positionReason"] = _lastReason,
                ["locatorMs"] = Math.Round(stats?.AvgElapsedMs ?? 0, 2),
                ["locatorAttempts"] = stats?.Attempts ?? 0,
                ["locatorSucceeded"] = stats?.Succeeded ?? 0,
                ["locatorFailed"] = stats?.Failed ?? 0,
                ["locatorLastReason"] = stats?.LastReason ?? string.Empty,
                ["positionFrames"] = _frames,
            };
        }
    }

    public void Dispose()
    {
        Reset();
        _stop.Cancel();   // 单槽交接靠取消唤醒消费线程，没有队列要收尾
        _worker?.GetAwaiter().GetResult();
        _stop.Dispose();
        _signal.Dispose();
    }

    /// <summary>
    /// 装配定位器。标定或底图缺失时保持关闭，箭头模板缺失时只提供坐标。<c>locator-calibration.json</c> 与 Worker 同目录，底图路径相对它解析。
    /// </summary>
    public static LocatorHost Create(AgentLog log, string baseDirectory, SceneAnchorSet? anchors = null)
    {
        var calibrationPath = Path.Combine(baseDirectory, CalibrationFileName);
        if (!File.Exists(calibrationPath))
        {
            log.Warn($"定位器未装配（{LocatorReasons.CalibrationMissing}：{calibrationPath}），位置能力保持关闭");
            return new LocatorHost(null, log, LocatorReasons.CalibrationMissing);
        }

        if (!LocatorCalibration.TryLoad(calibrationPath, out var calibration, out var reason) || calibration is null)
        {
            log.Warn($"定位器未装配（{reason}：{calibrationPath}），位置能力保持关闭");
            return new LocatorHost(null, log, reason);
        }

        var basemapPath = Path.IsPathRooted(calibration.BasemapFile)
            ? calibration.BasemapFile
            : Path.Combine(baseDirectory, calibration.BasemapFile);
        if (!MinimapBasemap.TryLoad(basemapPath, calibration, out var basemap, out reason) || basemap is null)
        {
            log.Warn($"定位器未装配（{reason}：{basemapPath}），位置能力保持关闭");
            return new LocatorHost(null, log, reason);
        }

        var arrowTemplate = anchors?.AnchorsOf(SceneId.World).FirstOrDefault(a => a.Name == "locator.arrow");
        if (!MinimapLocator.TryCreate(basemap, calibration, arrowTemplate, out var locator, out reason) || locator is null)
        {
            log.Warn($"定位器未装配（{reason}），位置能力保持关闭");
            return new LocatorHost(null, log, reason);
        }

        log.Info(
            $"定位器已装配：底图 {basemap.Width}x{basemap.Height} pxPerM={calibration.BasemapPxPerM:0.####} " +
            $"箭头模板={(arrowTemplate is null ? "缺失（不出朝向）" : arrowTemplate.Name)}");
        return new LocatorHost(locator, log);
    }

    /// <summary>标定文件名（与 Worker 可执行文件同目录；底图路径写在标定里，相对该目录）。</summary>
    public const string CalibrationFileName = "locator-calibration.json";

}
