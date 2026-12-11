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

    // 管道名随档案变（默认档案吃产品根令牌，其余档案各一份）：切换事务里会重新赋值，所以不是 readonly。
    private string _pipeName = Protocol.PipeName(Environment.UserName, PipeToken.LoadOrCreate(AppData));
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

    /// <summary>
    /// 更新时要等它们退出的进程：本体自己 + 正在跑的服务。
    /// 更新器拿这个列表等窗口落地，否则覆盖 exe 会撞「文件正在使用」。
    /// </summary>
    public IReadOnlyList<int> WorkerProcessIds
    {
        get
        {
            var ids = new List<int> { Environment.ProcessId };
            if (_worker is { HasExited: false } worker) ids.Add(worker.Id);
            return ids;
        }
    }

    /// <summary>正在连接中（按钮显示"连接中…"并禁点）。</summary>
    public bool IsConnecting => _connecting;

    /// <summary>一行日志（页面自己决定怎么显示）。</summary>
    public event Action<string>? LogAppended;

    /// <summary>状态变了（心跳、QueryState 回包、连接状态变化都会触发）。</summary>
    public event Action? AppStateChanged;

    /// <summary>
    /// 地图追踪要每秒读一次「我在哪」，空闲时把它抬成 1 秒轮询；关掉追踪就退回 5 秒，别白烧。
    /// </summary>
    public bool FastStatePoll { get; set; }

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

    // ===== 指令收发 =====

    /// <summary>
    /// 发一条指令并登记在途。返回请求 id（0 = 没发出去）。
    /// 超时后由看门狗统一报"指令超时"，这里不自己弹提示。
    /// </summary>
    public async Task<long> SendCommandAsync(string method, JsonNode? args = null, TimeSpan? timeoutOverride = null, HashSet<long>? trackIds = null)
    {
        // 档案切换进行中/已失败：新任务一律不接（停任务、查询照发）。
        if (!CanAcceptNewTask(method)) return 0;
        if (_pipe is null || !_pipe.IsConnected)
        {
            Append("管道未连接");
            return 0;
        }

        var id = Interlocked.Increment(ref _requestId);
        TrackReplyGeneration(id);
        // 先登记"这条回包要特别处理"再写管道：读循环是在另一条线程上收包的，
        // 写完之后再 Add 会有窗口期——回包先到就认不出来。
        trackIds?.Add(id);
        var timeout = timeoutOverride ?? TimeSpan.FromSeconds(method is Methods.StartTask or Methods.Stop ? 8 : 3);
        try
        {
            _requests.Track(id, method, Clock.NowTicks(), timeout);
            await PipeFraming.WriteAsync(_pipe, WireMessage.Command(id, method, WithIdentity(method, args)));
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
        TrackReplyGeneration(id);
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

        await SendCommandAsync(Methods.ExportDiagnostics, new JsonObject
            {
                ["note"] = "app-ui",
                // 顺带带上本次真正在读的地图目录：采集端据此核清单哈希，包里"库校验"段才有结论。
                ["mapRoot"] = XingYuan.Core.Maps.MapRoots.Resolve(AppContext.BaseDirectory),
            },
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
            await PipeFraming.WriteAsync(pipe, WireMessage.Command(id, Methods.QueryState, WithIdentity(Methods.QueryState, null)));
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
                var seconds = State.TaskRunning || FastStatePoll ? 1 : 5;
                _statePoller.Interval = TimeSpan.FromSeconds(seconds);
            }
        }
    }

}
