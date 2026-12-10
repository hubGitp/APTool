using System.Text.Json.Nodes;
using System.Windows.Threading;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Ipc;

namespace XingYuan.App;

/// <summary>
/// 心跳看门狗、探活、自动恢复与优雅收尾。判定链在 Core.WorkerWatchdog（纯状态机、有单测），
/// 这里只负责收发与重启。
/// </summary>
public partial class MainWindow
{
    // ===== 看门狗与自动恢复 =====

    private async Task WatchdogTickAsync()
    {
        if (!_started || _recovering) return;
        var now = Environment.TickCount64 / 1000.0;

        // 在途命令超时：发了没回（不是断线）也要报出来，否则界面永远"指令已发出"。
        var expired = _requests.TakeExpired(Clock.NowTicks());
        if (expired is { } timeout)
        {
            Append($"指令超时 #{timeout.Id} {timeout.Method}（>3s 未回包）");
        }

        var age = (DateTime.UtcNow - _lastHeartbeat).TotalSeconds;
        switch (_watchdogState.Observe(age, now))
        {
            case WatchdogVerdict.Probe:
                Append($"心跳中断 {age:F1}s，疑似失联，发探活请求");
                _connectionNote = "疑似失联（探活中）";
                RaiseStateChanged();
                var probeId = Interlocked.Increment(ref _requestId);
                _requests.Track(probeId, Methods.QueryState, Clock.NowTicks(), TimeSpan.FromSeconds(ProbeTimeoutSeconds));
                try
                {
                    await PipeFraming.WriteAsync(_pipe!, WireMessage.Command(probeId, Methods.QueryState));
                }
                catch (Exception ex)
                {
                    Append($"探活发送失败：{ex.Message}");
                }

                break;

            case WatchdogVerdict.ConfirmLost:
                Append($"{ProbeTimeoutSeconds:F1}s 探活无回包，判定服务失联");
                await RecoverAsync(now);
                break;

            case WatchdogVerdict.Backoff:
                Append("5 分钟内已自动重启 3 次，停止自动恢复；请手动点「启动服务」并检查日志");
                _connectionNote = "失联（已停止自动恢复）";
                _started = false;
                RaiseStateChanged();
                // 放弃恢复时也要把连接收掉，否则读线程仍挂在半死的管道上（句柄泄漏 + 迟到回包干扰界面）。
                try
                {
                    _readCts?.Cancel();
                    _pipe?.Dispose();
                }
                catch
                {
                    // 退出路径不抛异常
                }

                _pipe = null;
                break;
        }
    }

    private async Task RecoverAsync(double nowSeconds)
    {
        _recovering = true;
        try
        {
            _connectionNote = "失联";
            RaiseStateChanged();
            _requests.Clear();
            _watchdogState.OnHeartbeat();

            await TeardownWorkerAsync();
            _lastHeartbeat = DateTime.UtcNow;

            EnsureWorker();
            await ConnectAsync();
            _started = true;
            _connectionNote = "已连接（已重启服务）";
            _watchdogState.OnRestarted(nowSeconds);
            Append("服务已重启并重新连接");
        }
        catch (Exception ex)
        {
            Append($"恢复失败：{ex.Message}（请手动点「启动服务」）");
            _connectionNote = "失联";
        }
        finally
        {
            _recovering = false;
            RaiseStateChanged();
        }
    }

    /// <summary>
    /// 优雅收尾：先 Stop（服务会 ReleaseAll 按键），再断开管道，最后才 Kill。
    /// 直接 Kill 会让按住的键留在系统里。
    /// </summary>
    private async Task TeardownWorkerAsync()
    {
        try
        {
            if (_pipe is { IsConnected: true })
            {
                var stopId = Interlocked.Increment(ref _requestId);
                await PipeFraming.WriteAsync(_pipe, WireMessage.Command(stopId, Methods.Stop))
                    .WaitAsync(TimeSpan.FromMilliseconds(500));
            }
        }
        catch
        {
            // 卡死的服务收不到也正常
        }

        try
        {
            _readCts?.Cancel();
            _pipe?.Dispose();
        }
        catch
        {
            // 退出路径不抛异常
        }

        _pipe = null;
        _started = false;
        RaiseStateChanged();

        try
        {
            if (_worker is { HasExited: false })
            {
                if (!_worker.WaitForExit(500)) _worker.Kill();
                // 等旧进程真正退出：不等待就重启，新进程会撞单实例互斥、直接退出码 2。
                _worker.WaitForExit(2000);
            }
        }
        catch
        {
            // 忽略
        }
    }

}