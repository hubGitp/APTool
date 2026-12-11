using System.IO;

namespace XingYuan.VisualPatch;

/// <summary>
/// 产品根与补丁相关路径的唯一解析处：界面、命令行与自测断言都走这里，免得三处各拼一遍路径。
/// <para>
/// 布局（全部落在 <c>&lt;产品根&gt;\视觉\</c> 下，暂存与目标同卷，<c>File.Replace</c> 才不会跨卷失败）：
/// <list type="bullet">
/// <item><c>&lt;region&gt;\palette.bin</c>：真正被游戏读的覆盖文件；</item>
/// <item><c>_backup\&lt;region&gt;.bak</c>：应用前的原件字节；</item>
/// <item><c>_staging\&lt;region&gt;.bin</c>：待发布的载荷；</item>
/// <item><c>patch-journal.json</c> / <c>patch-receipt.json</c>：意图与回执。</item>
/// </list>
/// </para>
/// </summary>
public static class PatchPaths
{
    /// <summary>视觉补丁目录名（中文，直接给用户看）。</summary>
    public const string VisualFolderName = "视觉";

    /// <summary>补丁目录名。</summary>
    public const string BackupFolderName = "_backup";

    /// <summary>暂存目录名。</summary>
    public const string StagingFolderName = "_staging";

    /// <summary>目标色板文件名。</summary>
    public const string TargetFileName = "palette.bin";

    /// <summary>意图文件名。</summary>
    public const string JournalFileName = "patch-journal.json";

    /// <summary>回执文件名。</summary>
    public const string ReceiptFileName = "patch-receipt.json";

    /// <summary>默认产品根：<c>%LOCALAPPDATA%\XingYuan</c>（与 App 的数据目录同源，不另起一地）。</summary>
    public static string DefaultProductRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XingYuan");

    /// <summary>解析产品根：给了就用给的（相对路径按当前目录展开），没给就用默认根。</summary>
    public static string Resolve(string? productRoot) =>
        string.IsNullOrWhiteSpace(productRoot) ? DefaultProductRoot : Path.GetFullPath(productRoot.Trim());

    /// <summary>视觉补丁目录：<c>&lt;root&gt;\视觉</c>。</summary>
    public static string VisualDir(string root) => Path.Combine(root, VisualFolderName);

    /// <summary>某服区的补丁目录：<c>&lt;root&gt;\视觉\&lt;region&gt;</c>。</summary>
    public static string RegionDir(string root, string region) => Path.Combine(VisualDir(root), region ?? string.Empty);

    /// <summary>目标文件：<c>&lt;root&gt;\视觉\&lt;region&gt;\palette.bin</c>。</summary>
    public static string Target(string root, string region) => Path.Combine(RegionDir(root, region), TargetFileName);

    /// <summary>意图文件：<c>&lt;root&gt;\视觉\patch-journal.json</c>。</summary>
    public static string JournalFile(string root) => Path.Combine(VisualDir(root), JournalFileName);

    /// <summary>回执文件：<c>&lt;root&gt;\视觉\patch-receipt.json</c>。</summary>
    public static string ReceiptFile(string root) => Path.Combine(VisualDir(root), ReceiptFileName);

    /// <summary>备份目录：<c>&lt;root&gt;\视觉\_backup</c>。</summary>
    public static string BackupDir(string root) => Path.Combine(VisualDir(root), BackupFolderName);

    /// <summary>暂存目录：<c>&lt;root&gt;\视觉\_staging</c>。</summary>
    public static string StagingDir(string root) => Path.Combine(VisualDir(root), StagingFolderName);

    /// <summary>某服区的备份文件：<c>&lt;root&gt;\视觉\_backup\&lt;region&gt;.bak</c>。</summary>
    public static string Backup(string root, string region) =>
        Path.Combine(BackupDir(root), (region ?? string.Empty) + ".bak");

    /// <summary>某服区的暂存文件：<c>&lt;root&gt;\视觉\_staging\&lt;region&gt;.bin</c>。</summary>
    public static string Staging(string root, string region) =>
        Path.Combine(StagingDir(root), (region ?? string.Empty) + ".bin");

    /// <summary>
    /// <paramref name="path"/> 是否确实在 <paramref name="root"/> 之内（不含根本身）。
    /// 服区 id 来自命令行/界面，<c>..\..</c> 这种值只能靠这一处拦下来。
    /// </summary>
    public static bool IsInsideRoot(string root, string path)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(path)) return false;

        try
        {
            var fullRoot = Path.GetFullPath(root)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullPath = Path.GetFullPath(path);
            if (string.Equals(fullPath, fullRoot, StringComparison.OrdinalIgnoreCase)) return false;
            return fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            // 非法路径字符、超长路径：一律当作“不在根内”，让调用方报 outside-root 而不是抛栈。
            return false;
        }
    }
}
