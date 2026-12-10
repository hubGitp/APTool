using System.Security.Cryptography;
using System.Text;

namespace XingYuan.Core.Hosting;

/// <summary>
/// Worker 数据目录的唯一判定入口。默认 <c>%LOCALAPPDATA%\XingYuan\worker</c>，
/// <c>--data &lt;dir&gt;</c> 可整体覆盖——日志、<c>held-keys.json</c>、<c>runs.db</c>、<c>runs/</c>
/// 全部由它派生，所以覆盖一处就够，不需要每处各开一个开关。
///
/// 单实例 Mutex 名必须跟着数据目录走：两个 Worker 写不同目录却被同一个 Mutex 拦住，
/// 结果是测试连“起一个自己的 Worker”都做不到（后来者退出码 2），而它本来不碰用户的库。
/// </summary>
public static class DataDirectory
{
    /// <summary><c>%LOCALAPPDATA%\XingYuan</c>：产品根目录，日志/库/台账都在它下面。</summary>
    public static string ProductRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XingYuan");

    /// <summary>正式数据目录（用户真库所在），未指定 <c>--data</c> 时的默认值。</summary>
    public static string Official => Path.Combine(ProductRoot, "worker");

    /// <summary>
    /// 把 <c>--data</c> 的原始值解析成绝对路径。空/空白一律回落默认目录——
    /// 启动参数写错不该让 Worker 起不来（与 <c>--store</c> 的处置同口径）。
    /// </summary>
    public static string Resolve(string? overridePath)
        => string.IsNullOrWhiteSpace(overridePath) ? Official : Path.GetFullPath(overridePath);

    /// <summary>是不是正式数据目录（大小写、结尾分隔符都不敏感）。</summary>
    public static bool IsOfficial(string directory)
        => string.Equals(Normalize(directory), Normalize(Official), StringComparison.OrdinalIgnoreCase);

    /// <summary>是不是落在产品根目录下——会写库的工具（如 <c>--bench-import</c>）只认这一条护栏。</summary>
    public static bool IsUnderProductRoot(string directory)
    {
        var target = Normalize(directory);
        var root = Normalize(ProductRoot) + Path.DirectorySeparatorChar;
        return string.Equals(target, Normalize(ProductRoot), StringComparison.OrdinalIgnoreCase)
               || target.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 单实例 Mutex 名。正式目录沿用历史名字（升级不改行为），自定义目录追加路径指纹，
    /// 这样「测试 Worker + 用户正式 Worker」可以同时存在。
    /// </summary>
    public static string MutexName(string directory, string user)
    {
        var baseName = $"Local\\XingYuan.Worker.{user}";
        return IsOfficial(directory) ? baseName : $"{baseName}.{Fingerprint(directory)}";
    }

    /// <summary>
    /// 管道名。NamedPipeServerStream 允许多实例同名共存，所以「只挡 Mutex」不够：
    /// 自定义目录必须也把管道名岔开，否则测试实例会和正式实例抢同一个管道，
    /// 客户端连到哪个由系统决定（App 的 StartTask 可能落到临时库的 Worker 上）。
    /// </summary>
    public static string ScopedPipeName(string baseName, string directory)
        => IsOfficial(directory) ? baseName : $"{baseName}.{Fingerprint(directory)}";

    private static string Normalize(string path)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>
    /// 数据目录指纹。诊断包目录、管道名都用它做后缀：同一台机器上的多个 --data 实例必须彼此可分，
    /// 否则它们会抢同一个管道名、写同一个诊断目录。
    /// </summary>
    public static string Fingerprint(string directory)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(directory).ToLowerInvariant()));
        return Convert.ToHexString(bytes, 0, 4).ToLowerInvariant();
    }
}
