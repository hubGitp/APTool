using System.Threading;
using System.Windows;

namespace XingYuan.App;

/// <summary>
/// 应用入口。双开 App 会出现两套界面争同一个 Worker（单实例互斥在 Worker 侧保证只有一套采集），
/// 界面上表现为“第二个窗口永远连不上”，所以入口直接拒绝第二个实例（评审 P1-1 配套）。
/// </summary>
public partial class App : Application
{
    private Mutex? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        _singleInstance = new Mutex(true, $@"Local\XingYuan.App.{Environment.UserName}", out var isFirst);
        if (!isFirst)
        {
            MessageBox.Show("星渊工具已在运行，请不要重复打开。", "星渊",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(1);
            return;
        }

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
