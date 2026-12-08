using System.Diagnostics;
using System.IO;
using MapApp;
using XingYuan.Core.Framework;

namespace XingYuan.App.Services;

/// <summary>
/// 负责 Worker 子进程的完整生命周期：定位可执行文件 → 拉起进程（--pipe / --data-dir）→
/// 用 Core 的 WorkerClient 连接 → 消费事件流 → 断连检测 → 优雅退出。所有操作均异步，
/// UI 通过 Changed / Log 事件拿到状态（事件在后台线程触发，由 ViewModel 回 UI 线程）。
/// </summary>
public sealed class WorkerService : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object stateLock = new();

    /// <summary>
    /// 生命周期锁：保护 <see cref="stopGeneration"/> 与 client/process/lifetime/任务字段的
    /// 「检查 + 发布」和「检查 + 摘取」。StopAsync 的强制收尾与 ConnectAsync 的发布必须互斥，
    /// 否则关闭取消落在「连接已成功、尚未发布 client」之间时会重新挂回 client 并启动消费任务。
    /// 只在锁内做字段读写，不在锁内 await，避免引入无界等待。
    /// </summary>
    private readonly object lifecycleLock = new();

    /// <summary>停止代际：每次 StopAsync 自增，用于让进行中的 ConnectAsync 识别「已停止」。</summary>
    private long stopGeneration;

    private WorkerClient? client;
    private Process? process;
    private CancellationTokenSource? lifetime;
    private Task? consumeTask;
    private Task? monitorTask;
    private TaskState state = TaskState.Disconnected;

    public TaskState State { get { lock (stateLock) return state; } }

    /// <summary>当前定位到的 Worker 可执行文件路径（未定位到为空串）。</summary>
    public string WorkerPath { get; private set; } = "";

    /// <summary>本次连接使用的管道名。</summary>
    public string PipeName { get; private set; } = "";

    /// <summary>解析时尝试过的所有候选路径（含不存在者），用于诊断。</summary>
    public IReadOnlyList<string> SearchedPaths { get; private set; } = Array.Empty<string>();

    /// <summary>最近一次连接/断连的错误描述。</summary>
    public string? LastError { get; private set; }

    public event Action? Changed;
    public event Action<string>? Log;

    /// <summary>关闭总预算：优雅停 + 等进程退出 + 强制结束全部算在内不超过这个时间。</summary>
    public static readonly TimeSpan ShutdownBudget = TimeSpan.FromSeconds(8);

    /// <summary>
    /// 逐个通知订阅者并隔离异常：一个订阅者抛异常不能影响其它订阅者，
    /// 也不能把后台消费/监控循环带崩。
    /// </summary>
    private void RaiseChanged()
    {
        var handlers = Changed;
        if (handlers == null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action>())
        {
            try { handler(); }
            catch (Exception ex) { AppLog.Error("worker-service", ex, "Changed 订阅者异常"); }
        }
    }

    private void RaiseLog(string line)
    {
        var handlers = Log;
        if (handlers == null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action<string>>())
        {
            try { handler(line); }
            catch (Exception ex) { AppLog.Error("worker-service", ex, "Log 订阅者异常"); }
        }
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        await StopAsync(graceful: false, ct);

        // 记录停止代际：此后任何 StopAsync（含抢不到 gate 的强制收尾）都会让本次连接
        // 在发布 client / 启动任务前放弃。必须在等 gate 之前记录——否则「StopAsync 已强制
        // 收尾、ConnectAsync 仍在等 gate」时会用新代际继续连接并重新挂回 client。
        long generation;
        lock (lifecycleLock) generation = stopGeneration;

        try { await gate.WaitAsync(ct); }
        catch (OperationCanceledException)
        {
            // 已被取消：按「已停止」返回，不发布任何字段。
            LastError = "连接已取消";
            SetState(TaskState.Disconnected);
            return;
        }

        // 声明在 try 之外：catch 里要统一收尾（含刚建立但尚未发布的 client）。
        WorkerClient? connected = null;
        try
        {
            LastError = null;

            var searched = new List<string>();
            var path = WorkerResolver.Locate(searched);
            SearchedPaths = searched;

            if (path == null)
            {
                LastError = "未找到 Worker 可执行文件 XingYuan.Worker.exe";
                foreach (var candidate in searched)
                    RaiseLog("查找: " + candidate);
                SetState(TaskState.Disconnected);
                return;
            }

            WorkerPath = path;
            var pipe = "XingYuan.App." + Guid.NewGuid().ToString("N");
            var dataDir = DataDirectoryResolver.Resolve();
            PipeName = pipe;

            var startInfo = new ProcessStartInfo(path)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            startInfo.ArgumentList.Add("--pipe");
            startInfo.ArgumentList.Add(pipe);
            startInfo.ArgumentList.Add("--data-dir");
            startInfo.ArgumentList.Add(dataDir);

            var p = Process.Start(startInfo)!;
            // 在锁内发布进程句柄：与 StopAsync 的摘取互斥，避免「停止已摘取、连接又挂回进程」。
            lock (lifecycleLock) process = p;
            RaiseLog($"启动 Worker: {path}");
            RaiseLog($"  --pipe {pipe}");
            RaiseLog($"  --data-dir {dataDir}");
            _ = DrainAsync(p.StandardError, "[worker] ");
            _ = DrainAsync(p.StandardOutput, "[worker] ");

            // Worker 创建命名管道需要一点时间，失败则用全新 Client 重试（WorkerClient 单会话）。
            for (var attempt = 1; attempt <= 3 && !ct.IsCancellationRequested; attempt++)
            {
                var candidate = new WorkerClient();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    await candidate.ConnectAsync(pipe, timeout.Token);
                    connected = candidate;
                    break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    await candidate.DisposeAsync();
                    break; // 外部取消：不再重试，下面统一收尾，避免留下孤儿 Worker。
                }
                catch (Exception ex)
                {
                    await candidate.DisposeAsync();
                    RaiseLog($"连接尝试 {attempt}/3 失败: {ex.Message}");
                    bool exited;
                    try { exited = p.HasExited; } catch { exited = true; } // StopAsync 可能已强制收尾并释放句柄
                    if (exited)
                    {
                        try { RaiseLog($"Worker 已退出，退出码 {p.ExitCode}"); } catch { }
                        break;
                    }
                }
            }

            if (connected == null)
            {
                LastError = ct.IsCancellationRequested
                    ? "连接已取消"
                    : "无法连接 Worker（进程未就绪或已退出）";
                await KillAsync(p);
                Interlocked.CompareExchange(ref process, null, p);
                SetState(TaskState.Disconnected);
                return;
            }

            // 关键竞态：连接成功与发布 client 之间可能发生 StopAsync（强制收尾已先执行）。
            // 发布必须在 lifecycleLock 内重新读取停止代际与取消状态，与 StopAsync 的摘取互斥；
            // 若已停止则释放 connected、杀掉进程、返回 Disconnected，绝不发布 client。
            bool stopped;
            CancellationTokenSource? published = null;
            lock (lifecycleLock)
            {
                stopped = stopGeneration != generation || ct.IsCancellationRequested;
                if (!stopped)
                {
                    client = connected;
                    published = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    lifetime = published;
                }
            }

            if (stopped)
            {
                await AbandonConnectAsync(connected, null, p);
                return;
            }

            var token = published!.Token;
            SetState(connected.State); // HelloAck 携带的初始状态（Idle）
            RaiseLog($"已连接 Worker（会话 {connected.SessionId}），状态 {connected.State}");

            // 启动任务前在锁内再确认一次：期间若已停止，同样不得启动消费/监控任务。
            // 锁内只做字段读写与任务赋值，不 await。
            bool stoppedAgain;
            lock (lifecycleLock)
            {
                stoppedAgain = stopGeneration != generation || ct.IsCancellationRequested;
                if (!stoppedAgain)
                {
                    consumeTask = ConsumeAsync(connected, token);
                    monitorTask = MonitorAsync(p, token);
                }
            }

            if (stoppedAgain)
            {
                // 摘掉自己刚发布的字段（StopAsync 可能已先摘走），再统一收尾。
                Interlocked.CompareExchange(ref client, null, connected);
                Interlocked.CompareExchange(ref lifetime, null, published);
                await AbandonConnectAsync(connected, published, p);
                return;
            }
        }
        catch
        {
            // 任何意外失败都不能留下半连接状态的 Worker 进程。
            var p2 = Interlocked.Exchange(ref process, null);
            if (p2 != null) await KillAsync(p2);
            var lt2 = Interlocked.Exchange(ref lifetime, null);
            if (lt2 != null) { try { lt2.Cancel(); } catch { } try { lt2.Dispose(); } catch { } }
            var c2 = Interlocked.Exchange(ref client, null);
            if (c2 != null) { try { await c2.DisposeAsync(); } catch { } }
            else if (connected != null) { try { await connected.DisposeAsync(); } catch { } }
            SetState(TaskState.Disconnected);

            // 期间已停止或已取消：按「已停止」返回，不把异常抛给调用方。
            bool stoppedNow;
            lock (lifecycleLock) stoppedNow = stopGeneration != generation;
            if (stoppedNow || ct.IsCancellationRequested)
            {
                LastError = "连接已取消";
                return;
            }
            throw;
        }
        finally
        {
            gate.Release();
        }
    }

    public Task StopAsync(bool graceful = true) => StopAsync(graceful, CancellationToken.None);

    /// <summary>
    /// 停止 Worker。整个流程（等 gate → 优雅请求 → 断连 → 等退出 → 强制结束）共用
    /// <see cref="ShutdownBudget"/>；超时或 <paramref name="ct"/> 取消时强制结束进程，
    /// 保证不留下孤儿 Worker。重复调用是安全的（已停止时为空操作）。
    ///
    /// 注意：等 gate 也在预算内——若另一个 ConnectAsync 正在重试（最长 3×5 秒），
    /// 这里不会无限等待；抢不到 gate 时直接走强制收尾。
    /// </summary>
    public async Task StopAsync(bool graceful, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(ShutdownBudget);
        var token = budget.Token;

        // 第一次摘取 + 自增停止代际：立即让进行中的 ConnectAsync 在发布 client/启动任务前识别「已停止」。
        Detach(out var c, out var p, out var lt, out var ct2, out var mt);

        var acquired = false;
        try { await gate.WaitAsync(token); acquired = true; }
        catch { /* 预算耗尽或被取消：仍要强制收尾，不能留下 Worker 进程 */ }

        try
        {
            // 第二次摘取 + 自增代际：ConnectAsync 可能在等 gate / 强制收尾窗口内发布了 client，
            // 这里再取一次，保证停止之后不残留已发布字段、消费任务与进程。
            Detach(out var c2, out var p2, out var lt2, out var ct2b, out var mt2);

            if (c == null && p == null && lt == null && ct2 == null && mt == null &&
                c2 == null && p2 == null && lt2 == null && ct2b == null && mt2 == null)
            {
                SetState(TaskState.Disconnected);
                return;
            }

            foreach (var cli in new[] { c, c2 })
            {
                if (cli == null) continue;
                if (graceful && !token.IsCancellationRequested)
                {
                    try { await cli.RequestAsync("Shutdown", ct: token).WaitAsync(TimeSpan.FromSeconds(2), token); }
                    catch { /* 已断连、超时或被取消，忽略，后面统一强制收尾 */ }
                }
                try { await cli.DisposeAsync(); } catch { }
            }

            foreach (var l in new[] { lt, lt2 })
            {
                if (l == null) continue;
                try { l.Cancel(); } catch { /* 可能已被连接侧释放 */ }
            }

            foreach (var t in new[] { ct2, mt, ct2b, mt2 })
            {
                if (t == null) continue;
                try { await t.WaitAsync(token); } catch { }
            }

            foreach (var pr in new[] { p, p2 })
            {
                if (pr == null) continue;
                try { await pr.WaitForExitAsync(token); }
                catch { try { pr.Kill(true); pr.WaitForExit(); } catch { } }
                try { pr.Dispose(); } catch { }
                RaiseLog("Worker 已停止");
            }

            SetState(TaskState.Disconnected);
        }
        finally
        {
            if (acquired) gate.Release();
        }
    }

    /// <summary>
    /// 在 lifecycleLock 内自增停止代际并摘取全部生命周期字段。
    /// 与 ConnectAsync 的「检查 + 发布」互斥：摘取之后 ConnectAsync 不可能再挂回 client。
    /// 只在锁内做字段读写，不 await。
    /// </summary>
    private void Detach(out WorkerClient? c, out Process? p, out CancellationTokenSource? lt, out Task? ct2, out Task? mt)
    {
        lock (lifecycleLock)
        {
            stopGeneration++;
            c = Interlocked.Exchange(ref client, null);
            p = Interlocked.Exchange(ref process, null);
            lt = Interlocked.Exchange(ref lifetime, null);
            ct2 = Interlocked.Exchange(ref consumeTask, null);
            mt = Interlocked.Exchange(ref monitorTask, null);
        }
    }

    /// <summary>
    /// 停止/取消后的统一收尾：释放刚建立的 client、取消刚创建的 lifetime、杀掉刚拉起的进程，
    /// 回到 Disconnected。只用原子交换摘取字段、不持有 lifecycleLock，重复调用安全。
    /// </summary>
    private async Task AbandonConnectAsync(WorkerClient? connected, CancellationTokenSource? published, Process p)
    {
        LastError = "连接已取消";
        if (published != null)
        {
            try { published.Cancel(); } catch { }
            try { published.Dispose(); } catch { }
        }
        if (connected != null) { try { await connected.DisposeAsync(); } catch { } }
        Interlocked.CompareExchange(ref process, null, p);
        await KillAsync(p);
        SetState(TaskState.Disconnected);
    }

    private async Task ConsumeAsync(WorkerClient c, CancellationToken ct)
    {
        try
        {
            await foreach (var m in c.Events(ct))
            {
                if (m.Kind != MessageKind.Event) continue;
                if (m.Method is "task.state" or "task.progress")
                    SetState(m.State);
                RaiseLog($"事件 {m.Method}: {m.State}" +
                         (m.Progress > 0 ? $" {m.Progress}%" : "") +
                         (m.Error != "" ? " " + m.Error : ""));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { RaiseLog("事件流结束: " + ex.Message); }

        // 事件流终止（管道断开 / 心跳超时 / 主动 Dispose）都视为已断开。
        SetState(TaskState.Disconnected);
    }

    private async Task MonitorAsync(Process p, CancellationToken ct)
    {
        try
        {
            await p.WaitForExitAsync(ct);
            RaiseLog($"Worker 进程退出，退出码 {p.ExitCode}");
            SetState(TaskState.Disconnected);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { RaiseLog("进程监控结束: " + ex.Message); } // 句柄可能已被停止流程释放
    }

    private async Task DrainAsync(StreamReader reader, string prefix)
    {
        try
        {
            while (true)
            {
                var line = await reader.ReadLineAsync();
                if (line == null) break;
                if (!string.IsNullOrWhiteSpace(line)) RaiseLog(prefix + line);
            }
        }
        catch { /* 进程被终止时读取结束 */ }
    }

    private async Task KillAsync(Process p)
    {
        try
        {
            if (!p.HasExited) { p.Kill(true); p.WaitForExit(); }
        }
        catch { }
        try { p.Dispose(); } catch { }
    }

    private void SetState(TaskState next)
    {
        lock (stateLock)
        {
            if (state == next) return;
            state = next;
        }
        RaiseChanged();
    }

    public async ValueTask DisposeAsync() => await StopAsync(graceful: true, CancellationToken.None);
}
