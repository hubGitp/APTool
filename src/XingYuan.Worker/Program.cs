using System.Text;
using XingYuan.Core.Ipc;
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

var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XingYuan");
var dataDirectory = Path.Combine(appData, "worker");
Directory.CreateDirectory(dataDirectory);

var log = new AgentLog(Path.Combine(dataDirectory, "logs"), "worker");
log.Info($"worker starting pid={Environment.ProcessId} data={dataDirectory}");

// 单实例：双开会让两个 Worker 抢同一个管道和同一套 SendInput，F10 也会互相顶掉。
using var singleInstance = new Mutex(true, $@"Local\XingYuan.Worker.{Environment.UserName}", out var isFirst);
if (!isFirst)
{
    log.Warn("已有 Worker 实例在运行，本进程退出");
    Environment.Exit(ExitAlreadyRunning);
}

var token = PipeToken.LoadOrCreate(appData);
var pipeName = ArgValue("--pipe") ?? Protocol.PipeName(Environment.UserName, token);
if (string.IsNullOrWhiteSpace(pipeName))
{
    log.Error("管道名为空，退出");
    Environment.Exit(ExitBadStartup);
}

var host = new WorkerHost(log, dataDirectory);

// F10 紧急停止：独立线程装消息循环，避免和采集/任务线程抢锁。
var hotkeyThread = new Thread(() =>
{
    const int id = 0x5859; // 'XY'
    if (!Win32.RegisterHotKey(nint.Zero, id, 0, 0x79 /* F10 */))
    {
        log.Warn("RegisterHotKey(F10) 失败；紧急停止不可用，请用界面上的停止按钮");
        return;
    }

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
    var args = Environment.GetCommandLineArgs();
    for (var i = 1; i < args.Length - 1; i++)
    {
        if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
    }

    return null;
}
