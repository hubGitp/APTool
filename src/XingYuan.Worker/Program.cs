using System.Text;
using XingYuan.Core.Ipc;
using XingYuan.Core.Logging;
using XingYuan.Worker;
using XingYuan.Worker.Native;

Console.OutputEncoding = Encoding.UTF8;

var dataDirectory = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XingYuan", "worker");
Directory.CreateDirectory(dataDirectory);

var log = new AgentLog(Path.Combine(dataDirectory, "logs"), "worker");
log.Info($"worker starting pid={Environment.ProcessId} data={dataDirectory}");

var pipeName = ArgValue("--pipe") ?? Protocol.PipeName(Environment.UserName);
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

var serve = host.ServeAsync(pipeName);
await Task.WhenAny(serve, Task.Delay(Timeout.Infinite, shutdown.Token)).ConfigureAwait(false);
await host.ShutdownAsync().ConfigureAwait(false);
log.Info("worker exited");

string? ArgValue(string name)
{
    var args = Environment.GetCommandLineArgs();
    for (var i = 1; i < args.Length - 1; i++)
    {
        if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
    }

    return null;
}
