using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Ipc;

namespace XingYuan.App;

/// <summary>
/// 服务会话：Worker 进程、管道、心跳看门狗、自动恢复、指令收发与状态轮询。
/// 这里只跟"服务"打交道，不碰任何控件——页面通过 State / AppStateChanged / LogAppended 观察它。
/// </summary>
public partial class MainWindow
{
    private static readonly string AppData = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XingYuan");

    /// <summary>本地数据目录（设置、窗口状态、运行台账都在这里）。</summary>
    public static string DataFolder => AppData;

    private readonly string _pipeName = Protocol.PipeName(Environment.UserName, PipeToken.LoadOrCreate(AppData));
    private readonly JobObject _job = new();
    private Process? _worker;
    private NamedPipeClientStream? _pipe;
    private CancellationTokenSource? _readCts;
    private long _requestId;
    private bool _started;
    private bool _connecting;
    private bool _recovering;
    private DateTime _lastHeartbeat = DateTime.UtcNow;
    private DispatcherTimer? _watchdog;
    private DispatcherTimer? _statePoller;
    private long _lastPollId;
    private readonly HashSet<long> _diagnosticsRequests = new();

    // 等回包的指令（设置页改配置要看回包里的生效值与拒绝原因）。
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, TaskCompletionSource<WireMessage>> _awaiters = new();

    // 两段判定：心跳停 2.0s 只算"疑似"，发一条 QueryState 探活；探活 0.5s 内没回包才判死。
    // 判定链在 Core.WorkerWatchdog 里（纯状态机、有单测），这里只负责收发与重启；
    // 下面这个 0.5s 与状态机里的 probeTimeout 是同一个口径，改一个记得改另一个。
    private readonly RequestTracker _requests = new();
    private readonly WorkerWatchdog _watchdogState = new();
    private const double ProbeTimeoutSeconds = 0.5;

    /// <summary>服务是否已连接（页面据此禁用执行按钮）。</summary>
    public bool IsStarted => _started;

    /// <summary>正在连接中（按钮显示"连接中…"并禁点）。</summary>
    public bool IsConnecting => _connecting;

    /// <summary>一行日志（页面自己决定怎么显示）。</summary>
    public event Action<string>? LogAppended;

    /// <summary>状态变了（心跳、QueryState 回包、连接状态变化都会触发）。</summary>
    public event Action? AppStateChanged;

    /// <summary>诊断包导出完成（路径、大小、条目数、帧样本数、步骤样本数）。</summary>
    internal event Action<DiagnosticsResult>? DiagnosticsExported;

    /// <summary>快捷键请求清空日志（Ctrl+L）。</summary>
    public event Action? ClearLogRequested;

    internal sealed record DiagnosticsResult(string Path, long Bytes, int Entries, int Frames, int Steps);

    public void Append(string line) => LogAppended?.Invoke(line);

    private void RaiseStateChanged() => AppStateChanged?.Invoke();

    private void StartTimers()
    {
        // 心跳看门狗：Worker 卡死/被杀时管道仍然"已连接"，只有心跳会停。
        _watchdog = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _watchdog.Tick += async (_, _) => await WatchdogTickAsync();
        _watchdog.Start();

        // 状态轮询：空闲 5 秒一次、运行中 1 秒一次（方案 9 补充 5：页面不逐帧刷新）。
        _statePoller = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _statePoller.Tick += async (_, _) => await PollStateAsync();
        _statePoller.Start();
    }

    // ===== 启动 / 重启 =====

    /// <summary>启动并连接服务。按钮、--autostart、看门狗恢复都走这一条路径，避免三份逻辑各写一遍。</summary>
    public async Task StartWorkerAsync()
    {
        if (_started || _connecting) return;
        _connecting = true;
        RaiseStateChanged();
        try
        {
            EnsureWorker();
            await ConnectAsync();
            _started = true;
            _connectionNote = "已连接";
            Append($"已连接服务（pid={_worker?.Id}）");
        }
        catch (Exception ex)
        {
            Append($"连接失败：{ex.Message}");
            _connectionNote = "连接失败";
        }
        finally
        {
            _connecting = false;
            RaiseStateChanged();
        }
    }

    /// <summary>重启服务：先优雅收尾（服务会抬起按住的键），再重新拉起。</summary>
    public async Task RestartWorkerAsync()
    {
        if (_connecting || _recovering) return;
        _recovering = true;
        RaiseStateChanged();
        try
        {
            await TeardownWorkerAsync();
            EnsureWorker();
            await ConnectAsync();
            _started = true;
            _connectionNote = "已连接（已重启服务）";
            Append("服务已重启并重新连接");
        }
        catch (Exception ex)
        {
            Append($"重启失败：{ex.Message}");
            _connectionNote = "连接失败";
        }
        finally
        {
            _recovering = false;
            RaiseStateChanged();
        }
    }

    private void EnsureWorker()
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
            Arguments = $"--pipe {_pipeName} --selftest off",
        }) ?? throw new InvalidOperationException("服务启动失败");

        // 挂进 Job Object：App 异常退出/被杀时由内核收尸，避免服务常驻。
        if (!_job.TryAssign(_worker.Id))
        {
            Append("警告：服务未能加入 Job Object，App 崩溃时可能残留进程");
        }

        Append($"服务进程已拉起：{exe}");
    }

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
    // ===== 指令收发 =====

    /// <summary>
    /// 发一条指令并登记在途。返回请求 id（0 = 没发出去）。
    /// 超时后由看门狗统一报"指令超时"，这里不自己弹提示。
    /// </summary>
    public async Task<long> SendCommandAsync(string method, JsonNode? args = null, TimeSpan? timeoutOverride = null, HashSet<long>? trackIds = null)
    {
        if (_pipe is null || !_pipe.IsConnected)
        {
            Append("管道未连接");
            return 0;
        }

        var id = Interlocked.Increment(ref _requestId);
        // 先登记"这条回包要特别处理"再写管道：读循环是在另一条线程上收包的，
        // 写完之后再 Add 会有窗口期——回包先到就认不出来。
        trackIds?.Add(id);
        var timeout = timeoutOverride ?? TimeSpan.FromSeconds(method is Methods.StartTask or Methods.Stop ? 8 : 3);
        try
        {
            _requests.Track(id, method, Clock.NowTicks(), timeout);
            await PipeFraming.WriteAsync(_pipe, WireMessage.Command(id, method, args));
            Append($"→ {method} #{id}");
            return id;
        }
        catch (Exception ex)
        {
            trackIds?.Remove(id);
            _requests.Complete(id);
            Append($"发送失败：{ex.Message}");
            return 0;
        }
    }

    /// <summary>
    /// 发一条指令并等回包。设置页改配置要用回包里的生效值与拒绝原因，所以不能只发不等。
    /// 超时返回 null（不抛）：界面按"没回包"处理，不假装成功。
    /// </summary>
    public async Task<WireMessage?> RequestAsync(string method, JsonNode? args = null, TimeSpan? timeout = null)
    {
        if (_pipe is null || !_pipe.IsConnected)
        {
            Append("管道未连接");
            return null;
        }

        var id = Interlocked.Increment(ref _requestId);
        var awaiter = new TaskCompletionSource<WireMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _awaiters[id] = awaiter;
        try
        {
            await PipeFraming.WriteAsync(_pipe, WireMessage.Command(id, method, args));
            Append($"→ {method} #{id}");
            var finished = await Task.WhenAny(awaiter.Task, Task.Delay(timeout ?? TimeSpan.FromSeconds(5)));
            if (finished != awaiter.Task)
            {
                _awaiters.TryRemove(id, out _);
                Append($"指令超时 #{id} {method}");
                return null;
            }

            return await awaiter.Task;
        }
        catch (Exception ex)
        {
            _awaiters.TryRemove(id, out _);
            Append($"发送失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>导出诊断包（按钮与 Ctrl+E 共用）。打包慢，给足超时。</summary>
    public async Task ExportDiagnosticsAsync()
    {
        if (!_started)
        {
            Append("先启动服务");
            return;
        }

        await SendCommandAsync(Methods.ExportDiagnostics, new JsonObject { ["note"] = "app-ui" },
            TimeSpan.FromSeconds(30), _diagnosticsRequests);
    }

    /// <summary>
    /// 状态轮询：链进度、上次运行、可续列表、存储自述只能靠 QueryState 拿（心跳里不塞这些字段）。
    /// 不走 SendCommandAsync：那条路每条指令写两行日志，几秒一次会把真日志刷走。
    /// </summary>
    private async Task PollStateAsync()
    {
        var pipe = _pipe;
        if (pipe is not { IsConnected: true } || _connecting) return;
        var id = Interlocked.Increment(ref _requestId);
        _lastPollId = id;
        _requests.Track(id, Methods.QueryState, Clock.NowTicks(), TimeSpan.FromSeconds(3));
        try
        {
            await PipeFraming.WriteAsync(pipe, WireMessage.Command(id, Methods.QueryState, null));
        }
        catch (Exception ex)
        {
            _requests.Complete(id);
            Append($"状态轮询失败：{ex.Message}");
        }
        finally
        {
            // 运行中 1 秒一次、空闲 5 秒一次：页面不逐帧刷新，也不让"断在哪"等太久。
            if (_statePoller is not null)
            {
                _statePoller.Interval = State.TaskRunning ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(5);
            }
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
            if (_worker is { HasExited: false })
            {
                if (!_worker.WaitForExit(500)) _worker.Kill();
            }
        }
        catch
        {
            // 忽略
        }

        _job.Dispose();
    }
}