using System.Threading;
using System.Windows;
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
    }

    private void StartActivationListener()
    {
        _activation = AppActivation.TryOpen(null, out _);
        if (_activation is null) return;

        _activationThread = new Thread(() =>
        {
            // 每 500 毫秒醒一次：退出时能及时收线，不会留一个收不掉的僵尸后台线程。
            while (_activation is not null && _activation.WaitForSignal(500))
            {
                BringToFront();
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
        try
        {
            Dispatcher.Invoke(() =>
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
            });
        }
        catch (Exception ex) when (ex is TaskCanceledException or InvalidOperationException)
        {
            // 正在退出：这次唤回丢掉即可。
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _activation?.Dispose();
        _activation = null;
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
