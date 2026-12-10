using System.Threading;
using System.Windows;
using System.Windows.Threading;
using XingYuan.Core.Shell;

namespace XingYuan.App;

/// <summary>
/// 应用入口。双开 App 会出现两套界面争同一个 Worker，所以只允许一个实例真的跑起来。
///
/// 分发与桌面体验（C5）：第二个实例不再弹「已在运行」的框——用户双击图标的本意就是
/// 「我要看那个窗口」，所以敲一下唤回通道，让第一个实例把窗口从最小化拉起来放到最前，自己直接退出。
/// </summary>
public partial class App : Application
{
    private Mutex? _singleInstance;
    private AppActivation? _activation;
    private Thread? _activationThread;

    protected override void OnStartup(StartupEventArgs e)
    {
        _singleInstance = new Mutex(true, $@"Local\XingYuan.App.{Environment.UserName}", out var isFirst);
        if (!isFirst)
        {
            if (AppActivation.TrySignalExisting(null))
            {
                // 已经有窗口在跑了，叫它到前面来，这边什么都不做。
                Shutdown(0);
                return;
            }

            // 敲不动（上一个实例刚崩溃、事件还没释放干净）：退回原来的说法，别让用户以为程序没反应。
            MessageBox.Show("星渊工具已在运行，请不要重复打开。", "星渊",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(1);
            return;
        }

        StartActivationListener();
        base.OnStartup(e);
        ReportLastUpdate();
    }

    /// <summary>
    /// 上次交给独立更新器的结果只报一次（读完即删）。
    /// 覆盖发生在窗口退出之后，用户当时看不到任何过程，只能等下次启动时告知成功还是失败。
    /// </summary>
    private void ReportLastUpdate()
    {
        if (UpdateLauncher.TakeLastResult() is not { Length: > 0 } text) return;

        // 等主窗口画出来再弹，否则消息框会抢在界面之前、背后一片空白。
        Dispatcher.BeginInvoke(new Action(() => MessageBox.Show(text, "星渊 更新结果", MessageBoxButton.OK,
            text.StartsWith("成功", StringComparison.Ordinal) ? MessageBoxImage.Information : MessageBoxImage.Warning)),
            DispatcherPriority.ApplicationIdle);
    }

    private void StartActivationListener()
    {
        _activation = AppActivation.TryOpen(null, out _);
        if (_activation is null) return;

        _activationThread = new Thread(() =>
        {
            // 每 500 毫秒醒一次：超时只是这一轮没人敲，接着等；只有明确停止才收线。
            // 以前超时当“该退出了”，首次空闲超过 500 毫秒监听线程就没了，之后再双击图标没反应。
            while (true)
            {
                var result = _activation.Wait(500);
                if (result == ActivationWait.Stopped) break;
                if (result == ActivationWait.Signaled) BringToFront();
            }
        })
        {
            IsBackground = true,
            Name = "activation",
        };
        _activationThread.Start();
    }

    private void BringToFront()
    {
        if (Dispatcher.HasShutdownStarted) return;

        // 异步投递：后台线程不占 UI 线程，退出时 UI 线程等它也等不出互相卡住。
        Dispatcher.BeginInvoke(new Action(RestoreWindow), DispatcherPriority.Normal);
    }

    private void RestoreWindow()
    {
        if (MainWindow is not { } window) return;
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Show();
        window.Activate();
        // 前台权限被别人占着时 Activate() 会被系统忽略，闪一下置顶把窗口真的提到最前。
        var topmost = window.Topmost;
        window.Topmost = true;
        window.Topmost = topmost;
        window.Focus();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 先让监听线程看到停止状态、自己退出去，再释放事件：不等它退出就 Dispose，
        // 线程会卡在等句柄上，退出时就成了“UI 线程等后台线程、后台线程等一个已释放的句柄”。
        _activation?.Stop();
        if (_activationThread is { IsAlive: true } listener) listener.Join(TimeSpan.FromSeconds(2));
        _activationThread = null;
        _activation?.Dispose();
        _activation = null;
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
