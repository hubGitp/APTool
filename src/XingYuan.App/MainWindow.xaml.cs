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

    public MainWindow()
    {
        InitializeComponent();
        PipeText.Text = $"pipe: {_pipeName}";
        Loaded += (_, _) => Append("App 启动。点「启动 Worker」拉起执行进程。");
        Closed += (_, _) => Shutdown();
        NavList.SelectionChanged += OnNavChanged;

        // 心跳看门狗：Worker 卡死/被杀时管道仍然“已连接”，只有心跳会停（评审 P2-6）。
        _watchdog = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _watchdog.Tick += async (_, _) => await CheckHeartbeatAsync();
        _watchdog.Start();
    }

    private async Task CheckHeartbeatAsync()
    {
        if (!_started || _recovering) return;
        var age = (DateTime.UtcNow - _lastHeartbeat).TotalSeconds;
        if (age < 6) return;

        _recovering = true;
        try
        {
            Append($"Worker 心跳中断 {age:F0}s，判定失联，尝试恢复");
            WorkerStateText.Text = "失联";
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
            if (_worker is { HasExited: false }) _worker.Kill(); // 卡死的 Worker 只能重启

            EnsureWorker();
            await ConnectAsync();
            _started = true;
            _lastHeartbeat = DateTime.UtcNow;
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

    private async void OnStartClicked(object sender, RoutedEventArgs e)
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
                _lastHeartbeat = DateTime.UtcNow;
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
                Append(message.Error is null ? $"指令完成 #{message.RequestId}" : $"指令失败 #{message.RequestId}：{message.Error}");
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

    private async Task SendCommandAsync(string method, System.Text.Json.Nodes.JsonNode? args = null)
    {
        if (_pipe is null || !_pipe.IsConnected)
        {
            Append("管道未连接");
            return;
        }

        var id = Interlocked.Increment(ref _requestId);
        try
        {
            await PipeFraming.WriteAsync(_pipe, WireMessage.Command(id, method, args));
            Append($"→ {method} #{id}");
        }
        catch (Exception ex)
        {
            Append($"发送失败：{ex.Message}");
        }
    }

    private void Append(string line)
        => LogBox.AppendText($"{DateTime.Now:HH:mm:ss}  {line}{Environment.NewLine}");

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
