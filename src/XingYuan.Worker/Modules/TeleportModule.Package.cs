using System.IO;
using XingYuan.Core.Maps;

namespace XingYuan.Worker.Modules;

// TeleportModule 的地图包侧校验：产物里记的源哈希与磁盘现状比对，不一致即 drift。
// 单独一份文件只为守住「新增文件 ≤300 行」的红线，逻辑仍属于同一条起跑前置校验。
internal sealed partial class TeleportModule
{
    /// <summary>包里记录的源文件哈希与磁盘现状比对；返回第一处不一致的路径（相对包根）。</summary>
    private static string? Drift(MapPackage package, string packagePath)
    {
        // package.Source 是产物里的 "source" 字段（如 self-survey），不是文件路径；目录只能从实际打开的包路径取。
        // 源的相对路径是相对 raw/<mapId>/ 的（导入器口径），不是相对产物所在目录。
        var dir = Path.GetDirectoryName(packagePath) ?? string.Empty;
        var rawRoot = Path.Combine(dir, "raw", package.MapId);
        foreach (var source in package.Sources)
        {
            var path = ResolveSource(source.Path, rawRoot, dir);
            if (path is null) return source.Path;
            using var input = File.OpenRead(path);
            var actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(input));
            if (!string.Equals(actual, source.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return source.Path;
            }
        }

        return null;
    }

    /// <summary>
    /// 源文件定位：先按 raw/&lt;mapId&gt;/（导入器的口径），再退回产物目录（离线夹具会把源放在包旁边）。
    /// 两处都没有就返回 null——缺源等于漂移，不许当成“没漂移”放过。
    /// </summary>
    private static string? ResolveSource(string relative, string rawRoot, string packageDir)
    {
        if (Path.IsPathRooted(relative)) return File.Exists(relative) ? relative : null;
        foreach (var root in new[] { rawRoot, packageDir })
        {
            var candidate = Path.Combine(root, relative);
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }
}
