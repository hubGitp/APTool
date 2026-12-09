using System.IO.Pipes;
using XingYuan.Core.Ipc;
using XingYuan.Core.Logging;

namespace XingYuan.Worker;

/// <summary>
/// 长命令（录制 / 回放 / 输入探测 / 诊断导出）的派发、单飞与取消。
///
/// 这些命令会跑几十毫秒到十几秒，同步占着读循环就是 0-8 现象 B：
/// 回放期间 Stop / QueryState 全排在管道里进不来，而心跳照跳，App 看到的是“状态正常、按钮没反应”。
/// 现在读循环把命令转给这里立刻回去收下一条，完成后单独回包。
///
/// 单飞上限 1，第二个到达直接回 <c>busy:&lt;当前长命令&gt;</c>，**不排队**——
/// 排队会让用户以为“点了没反应”，和现象 B 是同一类体验问题。
/// </summary>
internal sealed class LongCommandDispatcher
{
    private readonly AgentLog _log;
    private readonly RecordingController _recording;
    private readonly ReplayController _replay;
    private readonly DiagnosticsController _diagnostics;

    private readonly SemaphoreSlim _slot = new(1, 1);
    private readonly object _gate = new();
    private string _current = string.Empty;
    private CancellationTokenSource? _cts;
    // “停止代次”：每次 Cancel() 自增。用来闭合「抢到槽 → 赋值 _cts」这段窗口里的丢失取消。
    private long _cancelMark;

    public LongCommandDispatcher(
        AgentLog log,
        RecordingController recording,
        ReplayController replay,
        DiagnosticsController diagnostics)
    {
        _log = log;
        _recording = recording;
        _replay = replay;
        _diagnostics = diagnostics;
    }

    /// <summary>读循环用这个判定“要不要交出控制权”。</summary>
    public static bool IsLongCommand(string? method) =>
        method is Methods.RecordStart or Methods.RecordStop or Methods.ReplayRun
            or Methods.InputProbe or Methods.ExportDiagnostics;

    public void Dispatch(
        NamedPipeServerStream stream,
        SemaphoreSlim writeLock,
        WireMessage command,
        CancellationToken connectionCt,
        CancellationToken shutdownCt)
    {
        var name = command.Method ?? string.Empty;

        // 先记一次停止代次再抢槽：Stop 可能正好发生在「抢到槽」与「赋值 _cts」之间，
        // 那一刻 Cancel() 看到的 _cts 还是 null，只检查令牌会漏掉这次 Stop。比对标记才能闭上这个窗口。
        var cancelMark = Interlocked.Read(ref _cancelMark);

        // 单飞：第二个长命令直接回 busy，不排队。
        if (!_slot.Wait(0))
        {
            _ = WriteReplyAsync(stream, writeLock,
                WireMessage.Reply(command.RequestId, false, $"busy:{Current}"), connectionCt);
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(connectionCt, shutdownCt);
        lock (_gate)
        {
            _current = name;
            _cts = cts;
        }

        // 抢槽到赋值之间可能已经来过 Stop / F10 / 断连：补一次检查，别让那次取消被永久丢掉。
        if (connectionCt.IsCancellationRequested
            || shutdownCt.IsCancellationRequested
            || Interlocked.Read(ref _cancelMark) != cancelMark)
        {
            cts.Cancel();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                WireMessage reply;
                try
                {
                    reply = await HandleAsync(command, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Stop / F10 / 连接断开取消：回一个明确的完成包，别让请求悬在那里。
                    reply = WireMessage.Reply(command.RequestId, false, $"canceled:{name}");
                }
                catch (Exception ex)
                {
                    _log.Error($"command {name} failed: {ex.Message}");
                    reply = WireMessage.Reply(command.RequestId, false, ex.Message);
                }

                await WriteReplyAsync(stream, writeLock, reply, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    _current = string.Empty;
                    _cts = null;
                }

                _slot.Release();
                try { cts.Dispose(); } catch (ObjectDisposedException) { /* 已被 Cancel 抢用 */ }
            }
        });
    }

    /// <summary>
    /// 取消在途长命令（Stop / F10 / 关机）。没有在途命令时也要推进停止代次：
    /// 这样才能收拾“命令已从管道读出、还没挂上 _cts”那一瞬间到达的取消。
    /// </summary>
    public void Cancel()
    {
        Interlocked.Increment(ref _cancelMark);
        CancellationTokenSource? cts;
        lock (_gate) cts = _cts;
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 刚好收尾完成：没有在途长命令
        }
    }

    private string Current
    {
        get { lock (_gate) return _current; }
    }

    private Task<WireMessage> HandleAsync(WireMessage command, CancellationToken ct)
    {
        // 这几个处理函数都是同步阻塞实现（建文件、跑回放、读光标、打 zip），
        // 派到线程池再 await，不占管道线程。
        return command.Method switch
        {
            Methods.RecordStart => Task.Run(() => _recording.Start(command), ct),
            Methods.RecordStop => Task.Run(() => _recording.Stop(command), ct),
            Methods.ReplayRun => _replay.RunAsync(command, ct),
            Methods.InputProbe => Task.Run(() => _diagnostics.InputProbe(command), ct),
            Methods.ExportDiagnostics => Task.Run(() => _diagnostics.Export(command), ct),
            _ => Task.FromResult(WireMessage.Reply(command.RequestId, false, $"unknown method {command.Method}")),
        };
    }

    /// <summary>
    /// 串行写一条回包。心跳和回包是两条独立的 Task，直接并发写会把帧头/载荷叉开。
    /// 对端已断/管道已关时回包写不出去不算致命，但必须在日志里留痕。
    /// </summary>
    private async Task WriteReplyAsync(NamedPipeServerStream stream, SemaphoreSlim writeLock, WireMessage reply, CancellationToken ct)
    {
        try
        {
            await WorkerHost.WriteLockedAsync(stream, writeLock, reply, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn($"回包写入失败 #{reply.RequestId}：{ex.Message}");
        }
    }
}
