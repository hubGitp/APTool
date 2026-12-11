using System.Diagnostics;
using System.Runtime.InteropServices;

namespace XingYuan.Launcher;

/// <summary>
/// 发布根下的入口 <c>APTool.exe</c>：只做一件事——把 <c>app\XingYuan.App.exe</c> 拉起来。
/// 自包含 .NET 程序的运行时 DLL 必须与 exe 同目录，所以真正的界面留在 <c>app\</c>，
/// 根上这个 exe 保持单文件小体量（发布根照「星原地图助手 发布版」的规矩：根下只有入口 + 三个文件夹）。
/// 目录名与 <c>XingYuan.Core/Hosting/InstallLayout.cs</c> 的 <c>AppFolderName</c>/界面 exe 名保持一致；
/// 启动器刻意不引用 Core：它要单文件裁剪，不能把 Core 的运行时依赖拖进根目录。
/// 命令行原样转交（<c>--autostart</c> 等由 App 自己认），工作目录设成 app 目录；拉起后立刻退出，
/// Worker 的生命周期仍由 App 自己（Job Object）管。
/// </summary>
internal static class Program
{
    private const string AppFolderName = "app";
    private const string AppExeName = "XingYuan.App.exe";
    private const string Caption = "星原助手";

    [STAThread]
    private static int Main(string[] args)
    {
        var baseDirectory = AppContext.BaseDirectory;
        var target = Path.Combine(baseDirectory, AppFolderName, AppExeName);
        if (!File.Exists(target))
        {
            // 兜底：老包把界面 exe 放在入口同级，遇到这种包也照样能启动
            var flat = Path.Combine(baseDirectory, AppExeName);
            if (!File.Exists(flat))
            {
                Error($"找不到 {AppFolderName}\\{AppExeName}。\n\n"
                    + $"入口要和 {AppFolderName} 文件夹放在同一目录，请整个发布包一起解压，别单独移动任何一个。\n"
                    + $"当前目录：{baseDirectory}");
                return 2;
            }

            target = flat;
        }

        try
        {
            var startInfo = new ProcessStartInfo(target)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(target) ?? baseDirectory,
            };
            foreach (var argument in args)
            {
                startInfo.ArgumentList.Add(argument);
            }

            Process.Start(startInfo);
            return 0;
        }
        catch (Exception ex)
        {
            Error($"启动界面失败：{ex.Message}\n\n{target}");
            return 1;
        }
    }

    private const uint MessageBoxIconError = 0x10;

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(nint hWnd, string text, string caption, uint type);

    private static void Error(string text) => MessageBox(0, text, Caption, MessageBoxIconError);
}
