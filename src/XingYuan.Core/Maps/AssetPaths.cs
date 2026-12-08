using System;
using System.Collections.Generic;
using System.IO;

namespace XingYuan.Core.Maps;

/// <summary>
/// 只读资产的定位。发布目录里资产在 exe 同级（<c>maps\</c>、<c>locator\</c>），
/// 开发/测试时资产在仓库的 <c>assets\</c> 下，而 bin 目录离仓库根隔了好几层。
/// 这里统一解析，全项目不要自己拼 <c>assets\maps</c>。
/// 永远不去 <c>vendor\</c> 里找：那是第三方源码，不是运行期资产。
/// </summary>
public static class AssetPaths
{
    /// <summary>从 bin 目录往上最多找几层（bin\Release\net10.0-windows10.0.19041.0 → 仓库根约 4 层）。</summary>
    private const int MaxWalkUp = 8;

    private static readonly object Lock = new();
    private static readonly Dictionary<string, string?> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>地图资产目录（meta.json / match / tiles / 点位 / 路线）。找不到返回 null。</summary>
    public static string? MapsDir => Resolve("maps");

    /// <summary>定位器脚本目录（navpos3.py 等）。找不到返回 null。</summary>
    public static string? LocatorDir => Resolve("locator");

    /// <summary>按目录名解析资产目录；结果缓存（同一进程内目录结构不会变）。</summary>
    public static string? Resolve(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        lock (Lock)
        {
            if (Cache.TryGetValue(name, out var cached)) return cached;
            string? found = Probe(name);
            Cache[name] = found;
            return found;
        }
    }

    /// <summary>清空缓存（测试切换根目录时用）。</summary>
    public static void Reset()
    {
        lock (Lock) Cache.Clear();
    }

    private static string? Probe(string name)
    {
        string baseDir = AppContext.BaseDirectory;

        // 1) 发布布局：exe 同级
        string direct = Path.Combine(baseDir, name);
        if (Directory.Exists(direct)) return direct;

        // 2) 发布布局的变体：exe 同级的 assets\<name>
        string underAssets = Path.Combine(baseDir, "assets", name);
        if (Directory.Exists(underAssets)) return underAssets;

        // 3) 开发布局：从 bin 目录往上找 <仓库根>\assets\<name>
        var dir = new DirectoryInfo(baseDir);
        for (int i = 0; i < MaxWalkUp && dir != null; i++, dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "assets", name);
            if (Directory.Exists(candidate)) return candidate;
        }
        return null;
    }
}
