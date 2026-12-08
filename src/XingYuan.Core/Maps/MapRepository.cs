using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MapApp;

namespace XingYuan.Core.Maps;

/// <summary>
/// 只读地图仓库：读取 <c>maps\</c> 下的 meta.json、点位 JSON、routes.json、categories.json、
/// places.json、difficulty.json。
/// <para>安全约束：地图 key 必须是纯数字白名单，meta.json 里的相对路径必须落在 maps 目录内，
/// 任何越界路径（绝对路径、<c>..</c>、非预期扩展名）一律拒绝，绝不因为资产被改写而读到目录外。</para>
/// <para>所有读取失败都只记录原因并返回空集合，不抛给界面：地图页要能显示"资产缺失"而不是崩掉。</para>
/// </summary>
public sealed class MapRepository
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly string[] ImageExtensions = { ".jpg", ".jpeg", ".png" };
    private static readonly string[] JsonExtensions = { ".json" };

    private readonly object _gate = new();
    private readonly Dictionary<string, MapMarker[]> _markerCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<int, MapMarker>> _markerIndex = new(StringComparer.Ordinal);

    private List<MapInfo>? _maps;
    private List<MapRoute>? _routes;
    private List<MapCategory>? _categories;
    private List<MapPlace>? _places;
    private MapDifficulty? _difficulty;
    private bool _difficultyLoaded;

    /// <summary>root 为空时用 <see cref="AssetPaths.MapsDir"/>（发布目录 / 仓库 assets）。</summary>
    public MapRepository(string? root = null)
    {
        string? dir = string.IsNullOrWhiteSpace(root) ? AssetPaths.MapsDir : root;
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            Root = Path.GetFullPath(dir);
        else
            LoadError = "缺少地图资产目录（maps\\），请重新解压完整安装包";
    }

    /// <summary>地图资产根目录（绝对路径）；资产缺失时为 null。</summary>
    public string? Root { get; }

    /// <summary>最近一次读取失败的原因（null = 没有失败过），界面用它给出明确提示。</summary>
    public string? LoadError { get; private set; }

    public bool IsAvailable => Root != null;

    /// <summary>地图列表（按 key 数字升序）。</summary>
    public IReadOnlyList<MapInfo> Maps
    {
        get { lock (_gate) return _maps ??= LoadMaps(); }
    }

    public IReadOnlyList<MapRoute> Routes
    {
        get { lock (_gate) return _routes ??= LoadJson<List<MapRoute>>("routes.json", "路线") ?? new List<MapRoute>(); }
    }

    public IReadOnlyList<MapCategory> Categories
    {
        get { lock (_gate) return _categories ??= LoadJson<List<MapCategory>>("categories.json", "分类") ?? new List<MapCategory>(); }
    }

    public IReadOnlyList<MapPlace> Places
    {
        get { lock (_gate) return _places ??= LoadJson<List<MapPlace>>("places.json", "地名") ?? new List<MapPlace>(); }
    }

    public MapDifficulty? Difficulty
    {
        get
        {
            lock (_gate)
            {
                if (_difficultyLoaded) return _difficulty;
                _difficultyLoaded = true;
                _difficulty = LoadJson<MapDifficulty>("difficulty.json", "难度");
                return _difficulty;
            }
        }
    }

    /// <summary>地图 key 白名单：1–8 位纯数字。其它一律拒绝。</summary>
    public static bool IsValidMapKey(string? key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > 8) return false;
        foreach (char c in key)
            if (c < '0' || c > '9') return false;
        return true;
    }

    public MapInfo? FindMap(string? key)
    {
        if (!IsValidMapKey(key)) return null;
        foreach (var map in Maps)
            if (string.Equals(map.Key, key, StringComparison.Ordinal)) return map;
        return null;
    }

    /// <summary>指定地图的全部点位（按文件原顺序，重复 id 以最后一个为准）。结果缓存。</summary>
    public IReadOnlyList<MapMarker> GetMarkers(string? mapKey)
    {
        if (!IsValidMapKey(mapKey)) return Array.Empty<MapMarker>();
        lock (_gate)
        {
            if (_markerCache.TryGetValue(mapKey!, out var cached)) return cached;
            var loaded = LoadMarkers(mapKey!);
            _markerCache[mapKey!] = loaded;
            var index = new Dictionary<int, MapMarker>(loaded.Length);
            foreach (var m in loaded) index[m.Id] = m;
            _markerIndex[mapKey!] = index;
            return loaded;
        }
    }

    public bool TryGetMarker(string? mapKey, int id, out MapMarker marker)
    {
        marker = null!;
        if (!IsValidMapKey(mapKey)) return false;
        GetMarkers(mapKey);
        lock (_gate)
        {
            return _markerIndex.TryGetValue(mapKey!, out var index) && index.TryGetValue(id, out marker!);
        }
    }

    // ---------------- 内部读取 ----------------

    private List<MapInfo> LoadMaps()
    {
        var list = new List<MapInfo>();
        if (Root == null) return list;

        Dictionary<string, MapMetaEntry>? meta;
        string metaPath = Path.Combine(Root, "meta.json");
        try
        {
            if (!File.Exists(metaPath))
            {
                LoadError = "缺少 maps\\meta.json";
                return list;
            }
            meta = JsonSerializer.Deserialize<Dictionary<string, MapMetaEntry>>(File.ReadAllBytes(metaPath), Options);
        }
        catch (Exception ex)
        {
            AppLog.Error("maps", ex, "解析 meta.json 失败");
            LoadError = "maps\\meta.json 解析失败：" + ex.Message;
            return list;
        }
        if (meta == null)
        {
            LoadError = "maps\\meta.json 内容为空";
            return list;
        }

        foreach (var kv in meta)
        {
            if (!IsValidMapKey(kv.Key) || kv.Value == null || kv.Value.Size <= 0)
            {
                AppLog.Error("maps", null, $"meta.json 条目非法，已跳过：{kv.Key}");
                continue;
            }
            var entry = kv.Value;
            string relImage = !string.IsNullOrWhiteSpace(entry.Match?.File) ? entry.Match!.File : entry.File;
            if (!TryResolveInside(relImage, ImageExtensions, out string imagePath))
            {
                AppLog.Error("maps", null, $"地图 {kv.Key} 的图片路径非法，已跳过：{relImage}");
                continue;
            }
            if (!TryResolveInside(entry.Markers, JsonExtensions, out string markersPath))
            {
                AppLog.Error("maps", null, $"地图 {kv.Key} 的点位路径非法，已跳过：{entry.Markers}");
                continue;
            }
            list.Add(new MapInfo(kv.Key, entry.Name ?? "", entry.Size, imagePath, markersPath,
                entry.Match?.Hash ?? ""));
        }
        list.Sort((a, b) => CompareKeys(a.Key, b.Key));
        return list;
    }

    private MapMarker[] LoadMarkers(string mapKey)
    {
        var map = FindMap(mapKey);
        if (map == null || !map.HasMarkers) return Array.Empty<MapMarker>();
        try
        {
            return JsonSerializer.Deserialize<MapMarker[]>(File.ReadAllBytes(map.MarkersPath), Options)
                   ?? Array.Empty<MapMarker>();
        }
        catch (Exception ex)
        {
            AppLog.Error("maps", ex, $"解析地图 {mapKey} 点位失败");
            LoadError = $"地图 {mapKey} 点位解析失败：" + ex.Message;
            return Array.Empty<MapMarker>();
        }
    }

    private T? LoadJson<T>(string fileName, string what) where T : class
    {
        if (Root == null) return null;
        string path = Path.Combine(Root, fileName);
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), Options);
        }
        catch (Exception ex)
        {
            AppLog.Error("maps", ex, $"解析 {fileName} 失败");
            LoadError = $"maps\\{fileName}（{what}）解析失败：" + ex.Message;
            return null;
        }
    }

    /// <summary>
    /// 把资产里的相对路径解析成绝对路径，并确认它没有跳出 maps 目录。
    /// 拒绝：空路径、绝对路径、含 <c>:</c> 或 <c>..</c> 的路径、扩展名不在白名单内的路径。
    /// </summary>
    private bool TryResolveInside(string? relative, string[] allowedExtensions, out string fullPath)
    {
        fullPath = "";
        if (Root == null) return false;
        if (string.IsNullOrWhiteSpace(relative)) return false;

        string rel = relative.Trim();
        if (rel.Length > 200) return false;
        if (Path.IsPathRooted(rel)) return false;
        if (rel.Contains(':') || rel.Contains("..", StringComparison.Ordinal)) return false;

        string ext = Path.GetExtension(rel);
        if (!allowedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) return false;

        string candidate;
        try { candidate = Path.GetFullPath(Path.Combine(Root, rel)); }
        catch { return false; }

        string rootWithSep = Path.TrimEndingDirectorySeparator(Root) + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase)) return false;

        fullPath = candidate;
        return true;
    }

    private static int CompareKeys(string a, string b)
    {
        if (int.TryParse(a, out int ia) && int.TryParse(b, out int ib)) return ia.CompareTo(ib);
        return string.CompareOrdinal(a, b);
    }
}
