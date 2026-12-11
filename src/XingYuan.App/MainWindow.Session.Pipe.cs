using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Hosting;
using XingYuan.Core.Ipc;

namespace XingYuan.App;

/// <summary>
/// 服务会话的「进程 + 管道」部分：拉起 Worker、握手、读循环、报文分派、退出清理。
/// 与 <c>MainWindow.Session.cs</c> 同属一个类型（partial），字段只在那边声明一次，这里不新造字段。
/// </summary>
public partial class MainWindow
{
    private void EnsureWorker(string? dataDirectory = null, SessionIdentity? identity = null)
    {
        if (_worker is { HasExited: false }) return;

        // 发布包里 Worker 单独放 worker\ 子目录（自包含，免和 App 的 runtime 文件打架）；
        // 开发态则和 App 同目录。两处都找一遍。
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "worker", "XingYuan.Worker.exe"),
            Path.Combine(AppContext.BaseDirectory, "XingYuan.Worker.exe"),
        };
        var exe = candidates.FirstOrDefault(File.Exists);
        if (exe is null)
        {
            throw new FileNotFoundException(
                "找不到 XingYuan.Worker.exe（worker\\ 或同级目录）。请先 build，或运行 scripts\\publish-selfcontained.ps1", candidates[0]);
        }

        _worker = Process.Start(new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            // 自测开关默认是开的：不带 off 的话发布包里会带着会真发鼠标事件的 demo.actions。
            Arguments = BuildWorkerArguments(dataDirectory, identity),
        }) ?? throw new InvalidOperationException("服务启动失败");

        // 挂进 Job Object：App 异常退出/被杀时由内核收尸，避免服务常驻。
        if (!_job.TryAssign(_worker.Id))
        {
            Append("警告：服务未能加入 Job Object，App 崩溃时可能残留进程");
        }

        Append($"服务进程已拉起：{exe}");
    }

    /// <summary>
    /// Worker 启动参数：管道名恒由 App 指定（两端才对得上）；非默认档案追加数据目录与身份三件套，
    /// 老路径（两个参数都为空）拼出来的字符串与从前一字不差。
    /// </summary>
    private string BuildWorkerArguments(string? dataDirectory, SessionIdentity? identity)
    {
        var args = $"--pipe {_pipeName} --selftest off";
        if (!string.IsNullOrWhiteSpace(dataDirectory)) args += $" --data \"{dataDirectory}\"";
        if (identity is { } id)
        {
            args += $" --account {id.AccountId} --region {id.RegionId} --generation {id.Generation}";
        }

        return args;
    }

    /// <summary>
    /// 每个档案自己的管道令牌：只有默认档案吃产品根的老令牌，其余档案用 AccountPaths.Root 下的独立一份。
    /// 判据只看档案 ID 是不是 default（与 Worker 侧一致），与代次无关。
    /// </summary>
    private static string PipeNameFor(AccountScope scope)
        => Protocol.PipeName(Environment.UserName, PipeToken.LoadOrCreate(
            string.Equals(scope.AccountId, AccountPaths.DefaultAccountId, StringComparison.Ordinal)
                ? AppData
                : AccountPaths.Root(scope)));
    private async Task ConnectAsync()
    {
        _pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!_pipe.IsConnected && DateTime.UtcNow < deadline)
        {
            try
            {
                await _pipe.ConnectAsync(300);
            }
            catch (TimeoutException)
            {
                // 继续等
            }
        }

        if (!_pipe.IsConnected) throw new TimeoutException("10 秒内没有连上服务管道");

        // 连上就重置心跳基准：否则基准还是窗口构造时的老时间，第一拍就直接误判"失联"。
        _lastHeartbeat = DateTime.UtcNow;
        _watchdogState.OnHeartbeat();
        _requests.Clear();
        _diagnosticsRequests.Clear();

        _readCts = new CancellationTokenSource();
        _ = Task.Run(() => ReadLoopAsync(_pipe, _readCts.Token));
    }
    private async Task ReadLoopAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && pipe.IsConnected)
            {
                var message = await PipeFraming.ReadAsync(pipe, ct);
                if (message is null)
                {
                    Append("服务断开连接");
                    Dispatcher.Invoke(() =>
                    {
                        _connectionNote = "已断开";
                        RaiseStateChanged();
                    });
                    break;
                }

                Dispatcher.Invoke(() => HandleMessage(message));
            }
        }
        catch (Exception ex)
        {
            Dispatcher.Invoke(() => Append($"读取失败：{ex.Message}"));
        }
    }
    private void HandleMessage(WireMessage message)
    {
        switch (message.Kind)
        {
            case Kinds.Hello:
                Append($"服务握手：版本 {message.Data?["workerVersion"]}，游戏进程 {message.Data?["gameProcess"]}");
                break;

            case Kinds.Heartbeat:
                // 心跳回来即撤销"疑似失联"；探活只是判定手段，它的回包同样作废。
                _lastHeartbeat = DateTime.UtcNow;
                if (_watchdogState.IsSuspect)
                {
                    _watchdogState.OnHeartbeat();
                    Append("心跳恢复，疑似失联已撤销");
                }

                _connectionNote = null;
                State.ApplyHeartbeat(message.Data);
                RaiseStateChanged();
                break;

            case Kinds.Reply:
                // 档案切换的迟到回包：代次对不上就直接丢，不改状态、也不让 await 方拿到它。
                if (ShouldDropReply(message.RequestId))
                {
                    Append($"丢弃过期回包 #{message.RequestId}（档案代次已变化）");
                    break;
                }
                var tracked = _requests.Complete(message.RequestId);
                if (_awaiters.TryRemove(message.RequestId, out var awaiter)) awaiter.TrySetResult(message);
                // 状态轮询的回包不进日志——几秒一条，写进去会把真日志刷走。
                if (message.RequestId != _lastPollId)
                {
                    Append(message.Error is null
                        ? $"指令完成 #{message.RequestId}{(tracked ? "" : "（未在途，可能是迟到的回包）")}"
                        : $"指令失败 #{message.RequestId}：{message.Error}");
                }

                // 只认"这批诊断请求"的回包再弹资源管理器：其它命令将来也可能回 path，
                // 按字段名判断会让用户莫名其妙看到窗口被抢焦点。
                if (_diagnosticsRequests.Remove(message.RequestId)
                    && message.Data?["path"]?.GetValue<string>() is { Length: > 0 } path)
                {
                    var result = new DiagnosticsResult(
                        path,
                        message.Data?["bytes"]?.GetValue<long>() ?? 0,
                        message.Data?["entries"]?.GetValue<int>() ?? 0,
                        message.Data?["frames"]?.GetValue<int>() ?? 0,
                        message.Data?["steps"]?.GetValue<int>() ?? 0);
                    Append($"诊断包已生成：{path}（{result.Bytes / 1024.0 / 1024.0:F1}MB，{result.Entries} 个条目，帧样本 {result.Frames}，步骤样本 {result.Steps}）");
                    DiagnosticsExported?.Invoke(result);
                }

                // QueryState 的回包才刷新状态（带 runningTask / resumableRuns）。
                if (message.Data?["runningTask"] is not null || message.Data?["resumableRuns"] is not null)
                {
                    State.ApplyState(message.Data);
                    RaiseStateChanged();
                }

                break;

            case Kinds.Event:
                Append($"[{message.Method}] {message.Data}");
                break;
        }
    }
    private void Shutdown()
    {
        _watchdog?.Stop();
        _statePoller?.Stop();
        try
        {
            if (_pipe is { IsConnected: true })
            {
                PipeFraming.WriteAsync(_pipe, WireMessage.Command(++_requestId, Methods.Stop))
                    .Wait(TimeSpan.FromMilliseconds(500));
            }
        }
        catch
        {
            // 退出路径不抛异常
        }

        try
        {
            _readCts?.Cancel();
            _pipe?.Dispose();
        }
        catch
        {
            // 同上
        }

        try
        {
            if (_worker is { HasExited: false } worker)
            {
                // 更新器在外面等这个进程真正落地才动文件；只发 Kill 不等退出等于没交差。
                if (!worker.WaitForExit(500))
                {
                    worker.Kill();
                    if (!worker.WaitForExit(5000)) Append("服务进程 5 秒内没有退出，更新可能被文件占用挡住");
                }
            }
        }
        catch
        {
            // 忽略
        }

        _job.Dispose();
    }
}
