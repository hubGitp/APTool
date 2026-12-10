using System.Text.Json.Nodes;
using XingYuan.Core.Frames;
using XingYuan.Core.Input;
using XingYuan.Core.Ipc;
using XingYuan.Core.Logging;
using XingYuan.Core.Replay;

namespace XingYuan.Worker;

/// <summary>
/// 录制与素材清理：帧按“有新帧才写”落盘，输入后端换成“转发 + 记录”装饰器。
///
/// 素材是 GB 级：启动时的清理仍在 WorkerHost 构造里做一次（<see cref="RecordingHousekeeping.Prune"/>），
/// 这里只管一段录制的生命周期。
/// </summary>
internal sealed class RecordingController
{
    private const long RecordingByteLimit = 2L * 1024 * 1024 * 1024;
    private const long FreeSpaceReserve = 256L * 1024 * 1024;

    private readonly AgentLog _log;
    private readonly CaptureSwitcher _switcher;
    private readonly InputArbiter _input;
    private readonly string _dataDirectory;

    private RecordingWriter? _recorder;
    private Thread? _recordThread;
    private volatile bool _recording;
    private volatile int _lastPublishedSeq;
    private string _recordingDirectory = string.Empty;
    /// <summary>本次录制装上去的输入装饰器：还原时只认它，不看租约（谁装谁拆）。</summary>
    private RecordingInputBackend? _installed;

    /// <summary>
    /// 录制启停的串行闸门。命令异步化后 RecordStart/RecordStop 跑在任务线程上，
    /// Stop 命令却仍在读循环里同步执行；不串行化会出现“Stop 先看到 _recorder==null
    /// 提前返回，Start 随后才装上录制线程”的窗口，回包说停了、录制其实还在跑。
    /// </summary>
    private readonly object _gate = new();

    public RecordingController(AgentLog log, CaptureSwitcher switcher, InputArbiter input, string dataDirectory)
    {
        _log = log;
        _switcher = switcher;
        _input = input;
        _dataDirectory = dataDirectory;
    }

    /// <summary>最近一段录制的目录（ReplayRun 不给 recording 时用它）。</summary>
    public string RecordingDirectory => _recordingDirectory;

    /// <summary>
    /// 录制内已发布的帧序号。动作里记的帧号必须是“录制内的第几帧”，不能是采集的全局序号：
    /// 回放进度自己从 0 数起，两个域一比就永远等不到（会白等到超时）。
    /// </summary>
    public int LastPublishedSeq => _lastPublishedSeq;

    public bool IsRecording => _recorder is not null;

    /// <summary>开始录制。</summary>
    public WireMessage Start(WireMessage command)
    {
        lock (_gate) return StartCore(command);
    }

    private WireMessage StartCore(WireMessage command)
    {
        if (_recorder is not null)
        {
            return WireMessage.Reply(command.RequestId, false, "record-already-running");
        }

        var frames = _switcher.Current;
        if (!frames.IsRunning)
        {
            return WireMessage.Reply(command.RequestId, false, "capture-not-running");
        }

        if (!frames.TryGetLatest(out var lease))
        {
            return WireMessage.Reply(command.RequestId, false, "no-frame");
        }

        FrameMeta meta;
        using (lease)
        {
            meta = lease.Meta;
        }

        // 带 ROI 的记录里，帧尺寸是 ROI 尺寸、ClientRect 已是 ROI 的屏幕矩形；
        // 回放会原样带回这个矩形，下游若按“客户区全尺寸”算 ROI 就会错一个偏移。
        // 与其录一段“看着能跑、其实坐标全偏”的素材，不如当场拒绝。
        if (frames.Options.Region is not null)
        {
            return WireMessage.Reply(command.RequestId, false, "record-region-unsupported:请先 SetConfig region=null 再录");
        }

        var name = RecordingWriter.SanitizeName(command.Data?["name"]?.ToString() ?? string.Empty);

        RecordingWriter writer;
        try
        {
            writer = RecordingWriter.Create(_dataDirectory, name, meta);
        }
        catch (Exception ex)
        {
            return WireMessage.Reply(command.RequestId, false, $"record-create-failed:{ex.Message}");
        }

        // 输入记录器包在真实后端外面：先转发再记录，录制不改真实时序。
        var recordingBackend = new RecordingInputBackend(_input.Backend, writer, () => _lastPublishedSeq);
        if (!_input.TryReplaceBackend(recordingBackend, out _))
        {
            writer.Dispose();
            return WireMessage.Reply(command.RequestId, false, "record-input-busy");
        }
        _installed = recordingBackend;

        _recorder = writer;
        _recordingDirectory = writer.Directory;
        _lastPublishedSeq = 0;
        _recording = true;
        _recordThread = new Thread(() => RecordLoop(writer)) { IsBackground = true, Name = "record-frames" };
        _recordThread.Start();
        _log.Info($"recording started: {writer.Directory} 输入后端={recordingBackend.Name}");

        return WireMessage.Reply(command.RequestId, true, null, new JsonObject
        {
            ["directory"] = writer.Directory,
            ["width"] = meta.Width,
            ["height"] = meta.Height,
            ["format"] = meta.Format.ToString(),
            ["inputBackend"] = recordingBackend.Name,
        });
    }

    /// <summary>录制线程：只写“新帧”，同一帧重复读到不重复落盘（否则回放的时间轴会被拉长）。</summary>
    private void RecordLoop(RecordingWriter writer)
    {
        var lastTicks = 0L;
        var nextSpaceCheck = 0L;
        string? reason = null;
        while (_recording)
        {
            try
            {
                if (writer.WriteFailed)
                {
                    reason = "record-write-failed";
                    break;
                }

                if (_switcher.Current.TryGetLatest(out var lease))
                {
                    using (lease)
                    {
                        if (lease.Meta.TimestampTicks != lastTicks)
                        {
                            lastTicks = lease.Meta.TimestampTicks;
                            var frameBytes = (long)lease.Meta.Stride * lease.Meta.Height;
                            if (writer.PixelBytes + frameBytes > RecordingByteLimit)
                            {
                                reason = "record-size-limit";
                                break;
                            }

                            if (Environment.TickCount64 >= nextSpaceCheck)
                            {
                                nextSpaceCheck = Environment.TickCount64 + 1000;
                                var volume = new DriveInfo(Path.GetPathRoot(writer.Directory)!);
                                if (volume.AvailableFreeSpace < FreeSpaceReserve + frameBytes)
                                {
                                    reason = "record-low-space";
                                    break;
                                }
                            }

                            if (writer.TryAppendFrame(lease.Meta, lease.Span))
                            {
                                _lastPublishedSeq = writer.FrameCount;
                            }
                            else
                            {
                                // 几何/格式变了：继续录只会录进废数据，直接停下并留痕。
                                reason = "record-frame-format-changed";
                                break;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                writer.Invalidate();
                reason = $"record-write-failed:{ex.GetType().Name}";
                break;
            }

            Thread.Sleep(10);
        }

        if (reason is null) return;
        _log.Warn($"录制提前结束：{reason}");
        _ = Task.Run(() =>
        {
            lock (_gate)
            {
                if (ReferenceEquals(_recorder, writer)) StopForShutdownCore();
            }
        });
    }

    /// <summary>停止录制并收尾（RecordStop 命令）。</summary>
    public WireMessage Stop(WireMessage command)
    {
        lock (_gate) return StopCore(command);
    }

    private WireMessage StopCore(WireMessage command)
    {
        if (_recorder is null)
        {
            // 录制早已结束，但装饰器可能因为某次还原失败残留在链上：这里再兜一次。
            TryRestoreInstalled("录制停止时");
            return WireMessage.Reply(command.RequestId, false, "record-not-running");
        }

        _recording = false;
        _recordThread?.Join(TimeSpan.FromSeconds(2));
        _recordThread = null;

        RecordingMeta meta;
        var writer = _recorder;
        _recorder = null;
        try
        {
            meta = writer.Close();
        }
        catch (Exception ex)
        {
            return WireMessage.Reply(command.RequestId, false, $"record-close-failed:{ex.Message}");
        }
        finally
        {
            TryRestoreInstalled("录制收尾时");
        }

        _log.Info($"recording stopped: frames={meta.FrameCount} actions={meta.ActionCount} dir={writer.Directory}");
        return WireMessage.Reply(command.RequestId, true, null, new JsonObject
        {
            ["directory"] = writer.Directory,
            ["frames"] = meta.FrameCount,
            ["actions"] = meta.ActionCount,
        });
    }

    /// <summary>
    /// 停止路径（Stop / 关机）里的录制收尾：录制要先于采集停下，
    /// 否则停止采集后录制线程还在等帧，文件也不会写 meta，这段录制等于作废。
    /// </summary>
    public void StopForShutdown()
    {
        lock (_gate) StopForShutdownCore();
    }

    private void StopForShutdownCore()
    {
        if (_recorder is null)
        {
            // 同 StopCore：录制已结束也要把残留装饰器收回来，这是「谁装谁拆」的最后一道。
            TryRestoreInstalled("录制停止时");
            return;
        }

        _recording = false;
        _recordThread?.Join(TimeSpan.FromSeconds(2));
        _recordThread = null;
        try { _recorder.Close(); } catch (Exception ex) { _log.Warn($"录制未完成：{ex.Message}"); }
        _recorder = null;
        TryRestoreInstalled("录制停止时");
    }

    /// <summary>
    /// 还原自己装上去的装饰器。用 TryReplaceBackend 会被「任务持有租约」挡回，装饰器就静默留在链上；
    /// 这里不看租约、也不要求录制还在跑，失败只记 Error 让人能看见。
    /// </summary>
    private bool TryRestoreInstalled(string when)
    {
        if (_installed is not { } installed) return true;
        if (_input.TryRestoreBackend(installed, installed.Inner))
        {
            _installed = null;
            return true;
        }

        _log.Error($"{when}没能还原输入后端（当前={_input.Backend.Name}）：录制装饰器可能仍挂在链上");
        return false;
    }
}
