using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using XingYuan.Core.Hosting;
using XingYuan.Core.Updates;

namespace XingYuan.App;

/// <summary>
/// 把更新交给独立更新器：App 不能覆盖自己的文件，也没法在退出之后继续干活。
/// 更新器整包复制到临时目录再运行（从安装目录之外跑，覆盖时不会踩到自己），
/// 等 App 与本次服务进程真的退出后才动文件；结果写在 <c>更新\上次更新结果.json</c>，下次启动报一次。
/// </summary>
internal static class UpdateLauncher
{
    /// <summary>安装根：发布包里界面在 app\，worker\ 与 updater\ 是它的同级兄弟；开发态就是程序目录本身。</summary>
    private static string InstallRoot => InstallLayout.Root(AppContext.BaseDirectory);

    /// <summary>更新器目录名（发布脚本把自包含更新器发布到安装根下的这个子目录）。</summary>
    public const string FolderName = InstallLayout.UpdaterFolderName;

    /// <summary>更新器可执行文件名。</summary>
    public const string ExeName = InstallLayout.UpdaterExeName;

    private const string UpdateFolderName = "更新";
    private const string ResultFileName = "上次更新结果.json";

    /// <summary>结果文件：更新器写、App 下次启动读（留在程序目录，发布根里不多出一个文件夹）。</summary>
    public static string ResultPath => Path.Combine(AppContext.BaseDirectory, UpdateFolderName, ResultFileName);

    /// <summary>
    /// 更新器是否随包带上（安装根的 <c>updater\</c>）。开发态输出目录里没有它，这时明确拒绝，
    /// 不再退回到“App 一边跑一边覆盖自己”的老做法。
    /// </summary>
    public static bool IsAvailable => File.Exists(InstallLayout.UpdaterExe(InstallRoot));

    /// <summary>拉起更新器；失败时给出中文原因（界面直接显示）。</summary>
    public static bool TryStart(
        string stagingDir,
        string manifestPath,
        string backupDir,
        IReadOnlyList<int> waitProcessIds,
        out string reason)
    {
        reason = string.Empty;
        if (!IsAvailable)
        {
            reason = $"包里没有 {FolderName}\\{ExeName}：更新要由独立更新器在 App 退出后覆盖，"
                     + "先在仓库根目录跑 scripts\\publish-selfcontained.ps1 打包";
            return false;
        }

        try
        {
            var work = Path.Combine(Path.GetTempPath(), "星原助手更新", Guid.NewGuid().ToString("N")[..8]);
            CopyDirectory(InstallLayout.UpdaterDir(InstallRoot), work);
            var options = new UpdateRunOptions(
                InstallRoot,
                stagingDir,
                manifestPath,
                ResultPath,
                backupDir,
                waitProcessIds,
                UpdateRunner.DefaultWait);
            Process.Start(new ProcessStartInfo(Path.Combine(work, ExeName), UpdateRunner.BuildArguments(options))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = work,
            });
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            reason = $"更新器起不来：{ex.Message}";
            return false;
        }
    }

    /// <summary>读上次更新的结果（读完删掉，只报一次）；没有就返回 null。</summary>
    public static string? TakeLastResult()
    {
        var text = UpdateRunner.ReadResult(ResultPath);
        try
        {
            if (File.Exists(ResultPath)) File.Delete(ResultPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 删不掉下次再报一遍，不算错。
        }

        return text;
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        }

        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)), overwrite: true);
        }
    }
}
