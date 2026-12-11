using System.Text.Json.Nodes;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Input;
using XingYuan.Core.Ipc;
using XingYuan.Core.Logging;
using XingYuan.Core.Replay;
using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;

namespace XingYuan.Worker;

/// <summary>
/// 回放：换回放帧源 + 假输入，跑“按录制动作重演”的任务图，最后回动作序列哈希。
///
/// 与拆分前唯一的语义差别：这里改成了真正的 async，并接受一个命令级取消令牌
/// （Stop 会取消它）。以前它用 <c>.GetAwaiter().GetResult()</c> 同步跑完整个回放，
/// 10 秒里整条管道都在等它，Stop / QueryState 全排在后面进不来。
/// </summary>
internal sealed class ReplayController
{
    private readonly AgentLog _log;
    private readonly CaptureSwitcher _switcher;
    private readonly InputArbiter _input;
    private readonly IRunStore _store;
    private readonly TaskRunner _runner;
    private readonly TaskCatalog _catalog;
    private readonly WorkerState _state;
    private readonly PauseToken _pause;
    private readonly RunOwnership _ownership;
    private readonly string _dataDirectory;
    private readonly Func<int> _publishedSeq;
    private readonly Func<string> _lastRecordingDirectory;
    private readonly CancellationToken _shutdown;

    public ReplayController(
        AgentLog log,
        CaptureSwitcher switcher,
        InputArbiter input,
        IRunStore store,
        TaskRunner runner,
        TaskCatalog catalog,
        WorkerState state,
        PauseToken pause,
        RunOwnership ownership,
        string dataDirectory,
        Func<int> publishedSeq,
        Func<string> lastRecordingDirectory,
        CancellationToken shutdown)
    {
        _log = log;
        _switcher = switcher;
        _input = input;
        _store = store;
        _runner = runner;
        _catalog = catalog;
        _state = state;
        _pause = pause;
        _ownership = ownership;
        _dataDirectory = dataDirectory;
        _publishedSeq = publishedSeq;
        _lastRecordingDirectory = lastRecordingDirectory;
        _shutdown = shutdown;
    }

    public async Task<WireMessage> RunAsync(WireMessage command, CancellationToken commandToken)
    {
        var recordingPath = command.Data?["recording"]?.ToString();
        if (string.IsNullOrWhiteSpace(recordingPath))
        {
            recordingPath = _lastRecordingDirectory();
        }

        if (string.IsNullOrWhiteSpace(recordingPath) || !Directory.Exists(recordingPath))
        {
            // 允许只给录制名（客户端只想知道“刚才那段”时不用记绝对路径）
            var byName = Path.Combine(_dataDirectory, "recordings", recordingPath ?? string.Empty);
            if (Directory.Exists(byName)) recordingPath = byName;
        }

        if (string.IsNullOrWhiteSpace(recordingPath) || !Directory.Exists(recordingPath))
        {
            return WireMessage.Reply(command.RequestId, false, $"recording-not-found:{recordingPath}");
        }

        if (!_state.TryTransition(WorkerState.Idle, WorkerState.Replaying, out var busy))
        {
            return WireMessage.Reply(command.RequestId, false, $"busy: {busy}");
        }

        // 开一代所有权：Stop / F10 / 关机之后，这次回放的 finally 不再有权写状态字。
        var runEpoch = _ownership.Begin();

        var timeoutMs = command.Data?["timeoutMs"]?.GetValue<int>() ?? 10000;
        // 令牌提前建好：准备段（拆帧源、开文件、换帧源、换后端）也必须可取消。
        // 建在准备段之后的话，Stop 落在这几十毫秒里就只能干等回放自己跑完。
        using var timeout = new CancellationTokenSource(timeoutMs);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, commandToken, _shutdown);
        var ct = linked.Token;
        var fake = new FakeInputBackend(_publishedSeq);
        var savedPreflight = _input.Preflight;
        var savedBackend = _input.Backend;
        var fakeInstalled = false;
        Recording? recording = null;
        ReplayFrameSource? source = null;
        var hash = string.Empty;
        var actions = 0;
        var expectedHash = string.Empty;
        var expectedActions = 0;
        string? failure = null;
        // 记下“当前这一代帧源”。收尾时只拆自己换上的那一代：
        // Stop 取消回放后会立刻回包，客户端可能马上 StartTask 并挂上新采集源；
        // 这时回放线程稍后执行的 finally 若无条件 Teardown，会把新采集源一起拆掉。
        var generation = -1;
        var swapped = false;

        try
        {
            ct.ThrowIfCancellationRequested();
            // 先把录制文件开起来，再拆采集源：TryStart 失败（文件坏/格式不认）时不能把用户正在用的
            // 采集源先拆掉——那样失败之后 capture.smoke / CapturePreview 全 no-frame，而状态已回到 idle。
            recording = Recording.Open(recordingPath);
            source = new ReplayFrameSource(recording);
            if (!source.TryStart(0, source.Options, out var failureReason))
            {
                return WireMessage.Reply(command.RequestId, false, $"replay-start-failed:{failureReason}");
            }

            _switcher.Teardown();
            generation = _switcher.Generation;

            // 回放期间“录制动作 vs 期望动作”在开头就取好：收尾时 recording 已经释放。
            expectedHash = ActionSequence.Hash(source.Actions);
            expectedActions = source.Actions.Count;

            ct.ThrowIfCancellationRequested();
            _switcher.Swap(source);
            swapped = true;
            generation = _switcher.Generation;
            // 回放不该被“窗口不在前台”拦住：它根本不碰真窗口
            ct.ThrowIfCancellationRequested();
            _input.Preflight = null;
            if (!_input.TryReplaceBackend(fake, out _))
            {
                return WireMessage.Reply(command.RequestId, false, "replay-input-busy");
            }

            fakeInstalled = true;

            var runId = $"{DateTime.Now:yyyyMMdd-HHmmss}-replay";
            var ctx = new TaskContext(
                runId, _switcher.Current, _input, _store, _log, () => PositionSnapshot.Unknown, _pause,
                dataDirectory: _dataDirectory);
            if (!_catalog.TryBuild("replay", ctx, command.Data, out var graph))
            {
                return WireMessage.Reply(command.RequestId, false, "unknown-task:replay");
            }

            var outcome = await _runner.RunAsync(graph, ctx, ct).ConfigureAwait(false);
            hash = ActionSequence.Hash(fake.Actions);
            actions = fake.Actions.Count;
            if (outcome.Status != TaskRunStatus.Succeeded)
            {
                failure = $"{outcome.Status}:{outcome.Reason}";
            }

            _log.Info($"replay finished: {outcome.Status} frames={source.FrameCount} actions={actions} hash={hash}");
        }
        catch (OperationCanceledException)
        {
            // Stop/关机 与 超时 是两件事：以前一律回 canceled:cancelled，事后分不清是"用户停的"还是"卡到超时"。
            var canceledByCaller = commandToken.IsCancellationRequested || _shutdown.IsCancellationRequested;
            failure = canceledByCaller ? "Canceled:canceled:replay.run" : $"Timeout:replay-timeout:{timeoutMs}";
            hash = ActionSequence.Hash(fake.Actions);
            actions = fake.Actions.Count;
            _log.Warn($"replay {failure} after {actions}/{expectedActions} actions");
        }
        catch (Exception ex)
        {
            failure = $"{ex.GetType().Name}:{ex.Message}";
            _log.Error($"replay failed: {ex}");
        }
        finally
        {
            _input.Preflight = savedPreflight;
            // 谁装谁拆：假后端是我们装上去的，租约也是在它上面发的，收回它不需要征求租约同意。
            // stop 超时的兜底路径可能已经替我们还原过——那就别再写一条会误导排障的 ERROR。
            if (fakeInstalled && !_input.TryRestoreBackend(fake, savedBackend) && !ReferenceEquals(_input.Backend, savedBackend))
            {
                _log.Error($"回放收尾没能还原输入后端（当前={_input.Backend.Name}）：假后端可能仍挂在链上");
            }
            // 帧源分两种收法：换上去的交给 Teardown（只拆自己那一代，别误伤 Stop 之后的新源）；
            // 还没换上去就被取消的（TryStart 已经起了线程）没人会替它停，必须自己停，
            // 否则那条 replay-frames 线程会对着已释放的 Recording 空转到进程退出。
            if (swapped && _switcher.Generation == generation)
            {
                _switcher.Teardown();
            }
            else if (!swapped)
            {
                source?.Stop();
            }

            recording?.Dispose();
            _ownership.TryEnd(runEpoch, () => _state.Set(WorkerState.Settle(_pause.IsPaused)));
        }

        // 中途被取消时也把已执行的动作数带回去：验收要看“假输入停在中断处”，
        // 只回一个错误串证明不了它真的停了。
        var data = new JsonObject
        {
            ["hash"] = hash,
            ["actions"] = actions,
            ["expected"] = expectedHash,
            ["expectedActions"] = expectedActions,
            ["recording"] = recordingPath,
        };

        if (failure is not null)
        {
            return WireMessage.Reply(command.RequestId, false, $"replay-failed:{failure}", data);
        }

        return WireMessage.Reply(command.RequestId, true, null, data);
    }
}
