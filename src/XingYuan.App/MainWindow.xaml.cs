using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Windows;
using System.Windows.Controls;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Ipc;

namespace XingYuan.App;

/// <summary>
/// Phase 0 的壳：只做“启动 Worker / 看状态 / 跑冒烟任务”。
/// 业务页面（一条龙、地图、家园）在 Phase 1 之后按 ViewModel 拆分，主窗口不再承载业务逻辑。
/// </summary>
public partial class MainWindow : Window
{
    private static readonly string AppData = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XingYuan");

    private readonly string _pipeName = Protocol.PipeName(Environment.UserName, PipeToken.LoadOrCreate(AppData));
    private readonly JobObject _job = new();
    private Process? _worker;
    private NamedPipeClientStream? _pipe;
    private CancellationTokenSource? _readCts;
    private long _requestId;
    private bool _started;
    private DateTime _lastHeartbeat = DateTime.UtcNow;
    private bool _recovering;
    private System.Windows.Threading.DispatcherTimer? _watchdog;

    // 两段判定：2.5s 只算“疑似”，发一条 QueryState 探活；0.8s 内没回包才判死。
    // 判定链在 Core.WorkerWatchdog 里（纯状态机、有单测），这里只负责收发与重启。
    private readonly RequestTracker _requests = new();
    private readonly WorkerWatchdog _watchdogState = new();
    private const double ProbeTimeoutSeconds = 0.5;

    public MainWindow()
    {
        InitializeComponent();
        PipeText.Text = $"pipe: {_pipeName}";
        Loaded += async (_, _) =>
        {
            Append("App 启动。点「启动 Worker」拉起执行进程。");
            // --autostart：开机自启/无人值守场景直接拉起 Worker；也是看门狗恢复路径的实测入口。
            if (Environment.GetCommandLineArgs().Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase)))
            {
                await StartWorkerAsync();
            }
        };
        Closed += (_, _) => Shutdown();
        NavList.SelectionChanged += OnNavChanged;

        // 心跳看门狗：Worker 卡死/被杀时管道仍然“已连接”，只有心跳会停（评审 P2-6）。
        _watchdog = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _watchdog.Tick += async (_, _) => await WatchdogTickAsync();
        _watchdog.Start();
    }

    private async Task WatchdogTickAsync()
    {
        if (!_started || _recovering) return;
        var now = Environment.TickCount64 / 1000.0;

        // 在途命令超时：发了没回（不是断线）也要报出来，否则界面永远“指令已发出”。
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
                WorkerStateText.Text = "疑似失联（探活中）";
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
                Append($"{ProbeTimeoutSeconds:F1}s 探活无回包，判定 Worker 失联");
                await RecoverAsync(now);
                break;

            case WatchdogVerdict.Backoff:
                Append("5 分钟内已自动重启 3 次，停止自动恢复；请手动点「启动 Worker」并检查日志");
                WorkerStateText.Text = "失联（已停止自动恢复）";
                _started = false;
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
            WorkerStateText.Text = "失联";
            _requests.Clear();
            _watchdogState.OnHeartbeat();

            // 优雅收尾优先：先 Stop（Worker 会 ReleaseAll 按键），等 500ms 再 Kill。
            // 直接 Kill 会让按住的键留在系统里（这正是 P0-4 修过的坑）。
            // 但进程已经死了就别白等那 500ms——它是 3 秒口径里最贵的一段。
            var workerAlive = _worker is { HasExited: false };
            if (workerAlive)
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
                    // 卡死的 Worker 收不到也正常
                }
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
            _lastHeartbeat = DateTime.UtcNow;

            if (_worker is { HasExited: false })
            {
                if (!_worker.WaitForExit(500)) _worker.Kill();
                // 等旧进程真正退出：不等待就重启，新 Worker 会撞单实例互斥、直接退出码 2。
                _worker.WaitForExit(2000);
            }

            EnsureWorker();
            await ConnectAsync();
            _started = true;
            _watchdogState.OnRestarted(nowSeconds);
            WorkerStateText.Text = "已连接（已重启 Worker）";
            Append("Worker 已重启并重新连接");
        }
        catch (Exception ex)
        {
            Append($"恢复失败：{ex.Message}（请手动点「启动 Worker」）");
            WorkerStateText.Text = "失联";
        }
        finally
        {
            _recovering = false;
        }
    }

    private void OnNavChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NavList.SelectedItem is ListBoxItem item && item.Content is string name)
        {
            StatusBarText.Text = $"{name} 页面尚未实现 —— Phase 0 只验证底层";
        }
    }

    private async void OnStartClicked(object sender, RoutedEventArgs e) => await StartWorkerAsync();

    /// <summary>启动并连接 Worker。按钮、--autostart、看门狗恢复都走这一条路径，避免三份逻辑各写一遍。</summary>
    private async Task StartWorkerAsync()
    {
        if (_started) return;
        try
        {
            EnsureWorker();
            await ConnectAsync();
            _started = true;
            WorkerStateText.Text = "已连接";
            Append($"已连接 Worker（pid={_worker?.Id}）");
        }
        catch (Exception ex)
        {
            Append($"连接失败：{ex.Message}");
            WorkerStateText.Text = "连接失败";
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
                "找不到 XingYuan.Worker.exe（worker\\ 或同级目录）。请先 build，或运行 scripts\\publish.ps1", candidates[0]);
        }

        _worker = Process.Start(new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            Arguments = $"--pipe {_pipeName}",
        }) ?? throw new InvalidOperationException("Worker 启动失败");

        // 挂进 Job Object：App 异常退出/被杀时由内核收尸，避免 Worker 常驻。
        if (!_job.TryAssign(_worker.Id))
        {
            Append("警告：Worker 未能加入 Job Object，App 崩溃时可能残留 Worker 进程");
        }

        Append($"Worker 进程已拉起：{exe}");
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

        if (!_pipe.IsConnected) throw new TimeoutException("10 秒内没有连上 Worker 管道");

        // 连上就重置心跳基准：否则基准还是窗口构造时的老时间，第一拍就直接误判“失联”。
        _lastHeartbeat = DateTime.UtcNow;
        _watchdogState.OnHeartbeat();
        _requests.Clear();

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
                    Append("Worker 断开连接");
                    Dispatcher.Invoke(() => WorkerStateText.Text = "已断开");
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
                Append($"Worker 握手：版本 {message.Data?["workerVersion"]}，游戏进程 {message.Data?["gameProcess"]}");
                break;

            case Kinds.Heartbeat:
                // 心跳回来即撤销“疑似失联”；探活只是判定手段，它的回包同样作废。
                _lastHeartbeat = DateTime.UtcNow;
                if (_watchdogState.IsSuspect)
                {
                    _watchdogState.OnHeartbeat();
                    Append("心跳恢复，疑似失联已撤销");
                }

                var fps = message.Data?["fps"]?.GetValue<double>() ?? 0;
                var dropped = message.Data?["dropped"]?.GetValue<long>() ?? 0;
                FpsText.Text = fps > 0 ? $"{fps:F1}" : "--";
                DropText.Text = dropped.ToString();
                ModeText.Text = message.Data?["captureMode"]?.GetValue<string>() ?? "--";
                WorkerStateText.Text = message.Data?["state"]?.GetValue<string>() switch
                {
                    "running" => "运行中",
                    "idle" => "空闲",
                    null => "已连接",
                    var s => s,
                };
                break;

            case Kinds.Reply:
                var tracked = _requests.Complete(message.RequestId);
                Append(message.Error is null
                    ? $"指令完成 #{message.RequestId}{(tracked ? "" : "（未在途，可能是迟到的回包）")}"
                    : $"指令失败 #{message.RequestId}：{message.Error}");

                // 只认"这次诊断请求"的回包再弹资源管理器：其它命令将来也可能回 path，
                // 按字段名判断会让用户莫名其妙看到窗口被抢焦点。
                if (message.RequestId == _diagnosticsRequestId && message.Data?["path"]?.GetValue<string>() is { Length: > 0 } path)
                {
                    var bytes = message.Data?["bytes"]?.GetValue<long>() ?? 0;
                    var entries = message.Data?["entries"]?.GetValue<int>() ?? 0;
                    var frames = message.Data?["frames"]?.GetValue<int>() ?? 0;
                    var steps = message.Data?["steps"]?.GetValue<int>() ?? 0;
                    Append($"诊断包已生成：{path}（{bytes / 1024.0 / 1024.0:F1}MB，{entries} 个条目，帧样本 {frames}，步骤样本 {steps}）");
                    StatusBarText.Text = path;
                    try
                    {
                        System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
                    }
                    catch (Exception ex)
                    {
                        Append($"打开目录失败：{ex.Message}");
                    }
                }

                break;

            case Kinds.Event:
                Append($"[{message.Method}] {message.Data}");
                break;
        }
    }

    private async void OnSmokeClicked(object sender, RoutedEventArgs e)
    {
        if (!_started)
        {
            Append("先启动 Worker");
            return;
        }

        await SendCommandAsync(Methods.StartTask, new System.Text.Json.Nodes.JsonObject
        {
            ["taskId"] = "capture.smoke",
        });
    }

    private async void OnStopClicked(object sender, RoutedEventArgs e)
    {
        if (!_started) return;
        await SendCommandAsync(Methods.Stop);
        WorkerStateText.Text = "已停止";
    }

    private long _diagnosticsRequestId;

    private async void OnDiagnosticsClicked(object sender, RoutedEventArgs e)
    {
        if (!_started)
        {
            Append("先启动 Worker");
            return;
        }

        // 打 zip + 抓一帧 + 读日志尾部：比普通指令慢，给足超时（几十 MB 日志时尤其明显）
        _diagnosticsRequestId = await SendCommandAsync(Methods.ExportDiagnostics, new System.Text.Json.Nodes.JsonObject
        {
            ["note"] = "app-ui",
        }, TimeSpan.FromSeconds(30));
    }

    private async Task<long> SendCommandAsync(string method, System.Text.Json.Nodes.JsonNode? args = null, TimeSpan? timeoutOverride = null)
    {
        if (_pipe is null || !_pipe.IsConnected)
        {
            Append("管道未连接");
            return 0;
        }

        var id = Interlocked.Increment(ref _requestId);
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
            _requests.Complete(id);
            Append($"发送失败：{ex.Message}");
            return 0;
        }
    }

    private void Append(string line)
    {
        // 长时间挂机时日志会一直加，TextBox 里几十万行不仅吃内存，滚动也变卡。
        // 只保留最近 1500 行，超出就整块裁掉前 500 行（裁一次的成本远小于每行都判断）。
        if (LogBox.LineCount > MaxLogLines)
        {
            var lines = LogBox.Text.Split('\n');
            LogBox.Text = string.Join('\n', lines.Skip(MaxLogLines - KeepLogLines));
            LogBox.CaretIndex = LogBox.Text.Length;
        }

        LogBox.AppendText($"{DateTime.Now:HH:mm:ss}  {line}{Environment.NewLine}");
    }

    private const int MaxLogLines = 1500;
    private const int KeepLogLines = 1000;

    private void Shutdown()
    {
        _watchdog?.Stop();
        // 先请求 Worker 停止（它会 ReleaseAll 按键），再断开、再等待，最后才 Kill。
        // 直接 Kill 会让“按住的 W/鼠标键”留在系统里（Phase 0 评审 P0-4）。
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



