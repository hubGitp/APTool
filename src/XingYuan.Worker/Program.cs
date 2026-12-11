using System.Text;
using XingYuan.Core.Storage;
using XingYuan.Core.Input;
using XingYuan.Core.Ipc;
using XingYuan.Core.Hosting;
using XingYuan.Core.Logging;
using XingYuan.Worker;
using XingYuan.Worker.Native;

Console.OutputEncoding = Encoding.UTF8;

// DPI 感知必须在任何窗口/采集调用之前设置：晚一步，拿到的 item.Size 与 SendInput 坐标
// 就会被系统按缩放虚拟化，缩放≠100% 时表现为“帧是 1920 宽、点击按 1536 算”。
try
{
    Win32.SetProcessDpiAwarenessContext(Win32.DpiAwarenessContextPerMonitorAwareV2);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"dpi awareness failed: {ex.Message}");
}

// 退出码约定（写进 README，供脚本/集成测试判定）：
// 0 正常退出 | 2 已有实例在跑 | 3 启动参数或环境异常 | 4 管道绑定失败 | 5 运行时致命异常
const int ExitOk = 0, ExitAlreadyRunning = 2, ExitBadStartup = 3, ExitPipeFailed = 4, ExitFatal = 5;

// 1ms 定时器精度：不设的话 Sleep(33-耗时) 实际会睡到 ~31ms，30fps 目标只能跑到 21fps。
Win32.timeBeginPeriod(1);

var appData = DataDirectory.ProductRoot;
// 1-10：--data <dir> 整体覆盖数据目录（日志 / held-keys.json / runs.db / runs/ 都由它派生），
// 默认仍是 %LOCALAPPDATA%\XingYuan\worker。集成场景与探针靠它跑临时目录，不再写正式库。
var dataArg = ArgValue("--data");
var dataDirectory = DataDirectory.Resolve(dataArg);
Directory.CreateDirectory(dataDirectory);

var log = new AgentLog(Path.Combine(dataDirectory, "logs"), "worker");
log.Info($"worker starting pid={Environment.ProcessId} data={dataDirectory} override={(dataArg is null ? "no" : "yes")}");

// 3-6 1B：会话身份三件套。缺省＝默认档案，老脚本一字不改；三件套不合法一律退出 3，
// 绝不「猜一个身份」跑下去——身份错了，隔离就全失效。
if (!SessionIdentity.TryParse(ArgValue("--account"), ArgValue("--region"), ArgValue("--generation"),
        out var session, out var sessionReason))
{
    log.Error($"启动参数不合法：{sessionReason}");
    Environment.Exit(ExitBadStartup);
}

log.Info($"session account={session.AccountId}/region={session.RegionId}/generation={session.Generation}");

// 单实例：双开会让两个 Worker 抢同一个管道和同一套 SendInput，F10 也会互相顶掉。
// 但 Mutex 名必须跟着数据目录走，否则 --data 起的测试实例会被正式实例挡住（退出码 2）。
using var singleInstance = new Mutex(true, DataDirectory.MutexName(dataDirectory, Environment.UserName), out var isFirst);
if (!isFirst)
{
    log.Warn("已有 Worker 实例在运行，本进程退出");
    Environment.Exit(ExitAlreadyRunning);
}

// 凭据目录跟着档案走：默认档案仍吃老路径（appData），老升级路径一个字都不变；
// 非默认档案落在 AccountPaths.Root(scope) 下，两台后端各一份管道令牌，谁也读不到别人的。
// 判断只看「档案 ID 是不是 default」：同一个默认档案换代次不该把令牌搬去新目录。
var credentialDirectory = string.Equals(session.AccountId, AccountPaths.DefaultAccountId, StringComparison.Ordinal)
    ? appData
    : AccountPaths.Root(session.Scope);
if (!string.Equals(credentialDirectory, appData, StringComparison.Ordinal))
{
    Directory.CreateDirectory(credentialDirectory);
}

var token = PipeToken.LoadOrCreate(credentialDirectory);
// 管道名也必须跟着数据目录走：NamedPipeServerStream 允许多实例同名共存，只挡 Mutex 的话
// 「--data 起的测试实例」会和正式实例抢同一个管道，客户端连到谁由系统决定——
// 后果是 App 的 StartTask 落到临时数据目录的 Worker 上（写测试库、按脚本真发键鼠）。
var pipeName = ArgValue("--pipe") ?? DataDirectory.ScopedPipeName(Protocol.PipeName(Environment.UserName, token), dataDirectory);
if (string.IsNullOrWhiteSpace(pipeName))
{
    log.Error("管道名为空，退出");
    Environment.Exit(ExitBadStartup);
}

// 崩溃兜底：上个进程若是被强杀（Job Object / 任务管理器），它按下的键还留在系统里。
// 台账是唯一可靠的信息源，这里先照着抬一遍，再开始干活。
var heldStore = new HeldKeyStore(Path.Combine(dataDirectory, "held-keys.json"));
var stale = HeldKeyStore.ReadStale(heldStore.FilePath);
if (stale.Keys.Length > 0 || stale.Buttons.Length > 0)
{
    log.Warn($"上个进程残留按下状态 keys={stale.Keys.Length} buttons={stale.Buttons.Length}，启动时先释放");
    SendInputBackend.ReleaseStale(heldStore);
}

// 自测任务默认注册：8 个集成场景依赖 capture.smoke / capture.longrun / demo.actions。
// 发布包若不想带“会真发鼠标事件”的自测图，启动参数加 --selftest off 即可（ReplayRun 仍常驻）。
var includeSelfTest = !IsOff(ArgValue("--selftest"));
// 1-9：--store=sqlite|jsonl，默认 sqlite；认不出时由 RunLedgerStores 告警并回落默认值。
var storeKind = ArgValue("--store");
var host = new WorkerHost(log, dataDirectory, heldStore, includeSelfTest, storeKind ?? RunLedgerKinds.Default, session);

// F10 紧急停止：独立线程装消息循环，避免和采集/任务线程抢锁。
var hotkeyThread = new Thread(() =>
{
    const int id = 0x5859; // 'XY'
    if (!Win32.RegisterHotKey(nint.Zero, id, 0, 0x79 /* F10 */))
    {
        // 注册失败（F10 被别的程序占用、或被全屏独占的游戏吞掉）不能就此放弃：
        // 紧急停止是安全底线，降级成 50ms 轮询 GetAsyncKeyState，用边沿触发避免重复喊停。
        HotkeyState.Report(false);
        log.Warn("RegisterHotKey(F10) 失败，降级为 GetAsyncKeyState 轮询");
        var wasDown = false;
        while (true)
        {
            var down = (Win32.GetAsyncKeyState(0x79) & 0x8000) != 0;
            if (down && !wasDown)
            {
                log.Warn("emergency stop triggered (polled F10)");
                host.EmergencyStop();
            }

            wasDown = down;
            Thread.Sleep(50);
        }
    }

    HotkeyState.Report(true);
    log.Info("F10 emergency stop registered");
    var msg = default(Win32.MSG);
    while (Win32.GetMessageW(out msg, nint.Zero, 0, 0) > 0)
    {
        if (msg.message == 0x0312 && msg.wParam == id) // WM_HOTKEY
        {
            host.EmergencyStop();
        }
    }
})
{ IsBackground = true, Name = "hotkey" };
hotkeyThread.Start();

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    log.Info("Ctrl+C，准备退出");
    shutdown.Cancel();
};

int exitCode = ExitOk;
try
{
    var serve = host.ServeAsync(pipeName);
    var stop = Task.Delay(Timeout.Infinite, shutdown.Token);
    var finished = await Task.WhenAny(serve, stop).ConfigureAwait(false);

    if (finished == serve)
    {
        // 必须 await 一次，否则异常被吞：管道绑定失败会被当成“正常退出”，App 端只能看到连接被拒。
        await serve.ConfigureAwait(false);
        log.Info("serve 循环结束（对端断开或已请求退出）");
    }
}
catch (IOException ex)
{
    log.Error($"管道绑定/读写失败：{ex.Message}");
    exitCode = ExitPipeFailed;
}
catch (Exception ex)
{
    log.Error($"worker 致命异常：{ex}");
    exitCode = ExitFatal;
}
finally
{
    await host.ShutdownAsync().ConfigureAwait(false);
    Win32.timeEndPeriod(1); // 恢复系统定时器精度：常驻高精度会显著增加整机功耗
    log.Info($"worker exited code={exitCode}");
    Environment.ExitCode = exitCode;
}

string? ArgValue(string name)
{
    // 两种写法都收：`--data <dir>`（与 Worker 其它参数一致）和 `--data=<dir>`（脚本/测试侧习惯）。
    // 只认其中一种会让「两边写了不同写法」变成静默跑在正式库上——那是这套开关最贵的错法。
    var args = Environment.GetCommandLineArgs();
    var inline = $"{name}=";
    for (var i = 1; i < args.Length; i++)
    {
        if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
        {
            return i + 1 < args.Length ? args[i + 1] : null;
        }

        if (args[i].StartsWith(inline, StringComparison.OrdinalIgnoreCase))
        {
            return args[i][inline.Length..];
        }
    }

    return null;
}

// 认 off/false/0/no 四种写法：启动脚本里写 --selftest false 也能关掉，不必记是哪种布尔字面量。
static bool IsOff(string? value) =>
    value is not null && (value.Equals("off", StringComparison.OrdinalIgnoreCase)
                          || value.Equals("false", StringComparison.OrdinalIgnoreCase)
                          || value.Equals("0", StringComparison.Ordinal)
                          || value.Equals("no", StringComparison.OrdinalIgnoreCase));
