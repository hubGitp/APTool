using System.IO;

namespace XingYuan.App.Services;

/// <summary>
/// 为 Worker 选择一个可写的数据目录。优先 %LOCALAPPDATA%\XingYuan\app-data，
/// 不可写时依次回退到临时目录与 App 自身目录。保证传给 Worker 的 --data-dir 一定可写。
/// </summary>
public static class DataDirectoryResolver
{
    public static string Resolve()
    {
        var preferred = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "XingYuan", "app-data");

        foreach (var candidate in Candidates(preferred))
            if (TryPrepare(candidate))
                return candidate;

        // 极端情况下所有候选都失败：仍返回首选路径，让 Worker 自行报错（不静默）。
        return preferred;
    }

    private static IEnumerable<string> Candidates(string preferred)
    {
        yield return preferred;
        yield return Path.Combine(Path.GetTempPath(), "XingYuan", "app-data");
        yield return Path.Combine(AppContext.BaseDirectory, "app-data");
    }

    private static bool TryPrepare(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, ".write-probe-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
