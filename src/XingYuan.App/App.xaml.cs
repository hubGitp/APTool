using System.Windows;
using System.Windows.Threading;
using MapApp;
using XingYuan.App.Services;

namespace XingYuan.App;

public partial class App : Application
{
    /// <summary>第二个实例被拒绝时的退出码（供进程级 smoke 断言）。</summary>
    public const int ExitAlreadyRunning = 3;

    /// <summary>UI 致命异常受控退出时的退出码。</summary>
    public const int ExitFatal = 4;

    private SingleInstanceGuard? _guard;
    private static int _fatalReported;

    /// <summary>自动化 smoke 专用：置 1 后不弹任何提示框，避免抢桌面焦点。</summary>
    private static bool NoPrompt =>
        Environment.GetEnvironmentVariable("XINGYUAN_NO_PROMPT") == "1";

    protected override void OnStartup(StartupEventArgs e)
    {
        // 1. 日志目录必须在任何其它初始化之前确定，保证最早的失败也能落盘。
        AppLog.Initialize();

        // 2. 单实例：第二个实例只提示并退出，绝不拉起第二个 Worker。
        _guard = SingleInstanceGuard.Acquire();
        if (!_guard.IsPrimary)
        {
            AppLog.Error("app", null, "已存在运行中的实例，本次启动被拒绝");
            Notify("星原工具已在运行", "星原工具已经在运行，请使用已打开的窗口。");
            Shutdown(ExitAlreadyRunning);
            return;
        }

        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        Exit += (_, _) => _guard?.Dispose();

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Error("app", e.Exception, "UI 线程未处理异常");
        e.Handled = true; // 接管是为了走「记录 → 提示一次 → 受控退出」，不是为了继续保活。

        if (Interlocked.Exchange(ref _fatalReported, 1) != 0) return;

        Notify("星原工具发生错误",
            "程序遇到无法恢复的错误，已记录详细日志并即将退出。\n\n日志位置：\n" + AppLog.FilePath);
        Application.Current?.Shutdown(ExitFatal);
    }

    private static void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        AppLog.Error("app", e.ExceptionObject as Exception, "非 UI 线程未处理异常");
    }

    private static void Notify(string title, string message)
    {
        if (NoPrompt)
        {
            Console.Error.WriteLine($"{title}: {message}");
            return;
        }
        try { MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Error); }
        catch { /* 提示框本身失败时仍要保证受控退出 */ }
    }
}
