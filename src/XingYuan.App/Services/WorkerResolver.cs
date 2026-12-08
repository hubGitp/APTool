using System.IO;

namespace XingYuan.App.Services;

/// <summary>
/// 定位 Worker 可执行文件。优先发布布局（App 目录下 worker\XingYuan.Worker.exe），
/// 开发布局回退到仓库 src\XingYuan.Worker\bin\{Configuration}\net10.0-windows10.0.19041.0\XingYuan.Worker.exe。
/// 不硬编码任何绝对路径；所有尝试过的候选都会收集到 searched，供诊断区展示。
/// </summary>
public static class WorkerResolver
{
    public const string WorkerExeName = "XingYuan.Worker.exe";
    public const string WorkerTfm = "net10.0-windows10.0.19041.0";

    public static string? Locate(IList<string> searched)
    {
        // 1. 发布布局：App 目录下 worker 子目录（最优先）。
        Add(searched, Path.Combine(AppContext.BaseDirectory, "worker", WorkerExeName));
        // 2. 同目录兜底。
        Add(searched, Path.Combine(AppContext.BaseDirectory, WorkerExeName));

        // 3. 开发布局：从 App 输出目录逐级向上找仓库根，命中 src\XingYuan.Worker 后枚举各配置。
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var workerDir = Path.Combine(dir.FullName, "src", "XingYuan.Worker");
            if (!Directory.Exists(workerDir)) continue;
            var bin = Path.Combine(workerDir, "bin");
            if (!Directory.Exists(bin)) continue;
            foreach (var configDir in OrderConfigs(Directory.GetDirectories(bin)))
                Add(searched, Path.Combine(configDir, WorkerTfm, WorkerExeName));
        }

        foreach (var candidate in searched)
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);

        return null;
    }

    private static void Add(IList<string> searched, string path)
    {
        var full = Path.GetFullPath(path);
        if (!searched.Contains(full, StringComparer.OrdinalIgnoreCase))
            searched.Add(full);
    }

    private static IEnumerable<string> OrderConfigs(string[] configDirs)
    {
        var current = CurrentConfiguration();
        return configDirs
            .Select(d => (Path: d, Name: Path.GetFileName(d)))
            .OrderByDescending(x => string.Equals(x.Name, current, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(x => string.Equals(x.Name, "Release", StringComparison.OrdinalIgnoreCase))
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Path);
    }

    private static string CurrentConfiguration()
    {
#if DEBUG
        return "Debug";
#else
        return "Release";
#endif
    }
}
