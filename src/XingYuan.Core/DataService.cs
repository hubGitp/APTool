using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace MapApp;

/// <summary>数据加载与持久化服务。</summary>
public static class DataService {
    public static FeaturedProgress Featured { get; set; } = new();
    public static string BaseDir { get; } = AppContext.BaseDirectory;
    public static string MapsDir => Path.Combine(BaseDir, "maps");

    // 地图元信息（名称对齐网站，size 为坐标缩放后的画布尺寸）
    // 内置默认仅作 maps/meta.json 缺失/损坏时的回退；正常从 meta.json
    // 动态加载（数据驱动：网站新增地图随「数据更新」自动出现，无需改代码）
    private static readonly Dictionary<string, (string Name, int Size)> MapOrderDefault = new()
    {
        ["100"] = ("新芽山谷", 4096),
        ["101"] = ("弗利斯城邦", 4096),
        ["200"] = ("夏露露村", 2048),
        ["701"] = ("家园", 4096),
    };

    public static Dictionary<string, (string Name, int Size)> MapOrder { get; } = new(MapOrderDefault);

    // 各场景底图文件名（meta.json 的 file 字段；缺省回退 <scene>.jpg 兼容旧数据包）
    private static readonly Dictionary<string, string> _mapFile = new();
    // 完整 meta 条目（P1 的 match / display 从这里取）
    private static readonly Dictionary<string, MapMeta> _mapMeta = new();

    private static readonly Dictionary<string, List<MapMarker>> _markerCache = new();

    // 诊断用只读计数（DiagLog 每 15 秒读一次）
    // 图标/底图的解码缓存在应用层（WPF）里，Core 不再持有位图
    public static int MarkerCacheCount
    {
        get
        {
            int n = 0;
            foreach (var v in _markerCache.Values) n += v.Count;
            return n;
        }
    }

    public static List<Category> Categories { get; private set; } = new();

    // 预设路线
    public static List<RouteDef> Routes { get; private set; } = new();

    // 地区名称标注
    public static List<Place> Places { get; private set; } = new();

    // 难度配置
    public static DifficultyConfig Difficulty { get; private set; } = new();

    // 探索记录：mapKey -> HashSet<id>
    public static Dictionary<string, HashSet<long>> Collected { get; private set; } = new();

    // 星结记录：mapKey -> HashSet<id>（奇波栖息地）
    public static Dictionary<string, HashSet<long>> Starred { get; private set; } = new();

    // 自定义标记
    public static List<CustomMarker> CustomMarkers { get; private set; } = new();

    // 分类可见性
    public static Dictionary<string, bool> Visibility { get; } = new();

    // 应用设置
    public static AppSettings Settings { get; set; } = new();

    // ---------------- 持久化路径 ----------------
    // 路径解析全部交给 DataPaths（已做可写探测与回退），这里只做别名，调用方不必关心细节。
    private static bool _stateLoaded;   // 未完成 LoadState 前禁止 SaveState，避免用默认值把用户记录覆盖掉

    /// <summary>用户数据目录的原始路径（可能被安全软件或目录属性挡掉，写文件请用 <see cref="DataRoot"/>）。</summary>
    public static string UserDataDir => DataPaths.UserDataDir;

    /// <summary>
    /// 实际使用的数据目录：用户数据目录不可写时依次回退程序目录和 %APPDATA%。
    /// 路线库、诊断包、说明.txt 都必须走这里，不要再自己拼 UserDataDir。
    /// </summary>
    public static string DataRoot => DataPaths.Root;

    /// <summary>数据目录是否发生了回退（实际目录不是「用户数据」）。</summary>
    public static bool DataRootIsFallback => DataPaths.IsFallback;

    /// <summary>进度数据的完整路径（搬旧数据失败时可能指向旧位置）。</summary>
    public static string DataFile => DataPaths.ProgressFile;

    /// <summary>目录不存在就建，并确认真的可写。</summary>
    public static bool TryPrepareWritable(string dir) => DataPaths.TryPrepareWritable(dir);

    /// <summary>去掉文件的只读属性。</summary>
    public static void ClearReadOnly(string path) => DataPaths.ClearReadOnly(path);

    public static void LoadCategories()
    {
        var path = Path.Combine(MapsDir, "categories.json");
        // 缺地图数据时不要抛英文的 DirectoryNotFoundException：解压了只有程序文件的更新包就会出现这种情况
        if (!File.Exists(path))
            throw new FileNotFoundException(
                $"缺少地图数据：{path}\n请使用完整安装包，或在「快捷设置 → 更新数据」下载地图数据。", path);
        Categories = JsonSerializer.Deserialize<List<Category>>(File.ReadAllText(path)) ?? new();
        // 初始化可见性：默认全部未选中（false），避免首次启动加载全部图标卡顿；
        // 用户手动勾选后通过 Settings.Visibility 持久化，下次启动恢复。
        foreach (var g in Categories)
        {
            Visibility["t" + g.Id] = false;
            foreach (var s in g.Subcategories)
            {
                Visibility["t" + g.Id + ":s" + s.Id] = false;
                foreach (var it in s.Items)
                    Visibility["t" + g.Id + ":s" + s.Id + ":i" + it.Id] = false;
            }
        }
    }

    /// <summary>将持久化的分类可见性应用到 Visibility（若存在）。</summary>
    private static void ApplySavedVisibility()
    {
        if (Settings.Visibility == null || Settings.Visibility.Count == 0) return;
        foreach (var kv in Settings.Visibility)
            Visibility[kv.Key] = kv.Value;
    }

    public static List<MapMarker> LoadMarkers(string mapKey)
    {
        if (_markerCache.TryGetValue(mapKey, out var cached)) return cached;
        var path = Path.Combine(MapsDir, mapKey + ".json");
        // 缺文件就当作「这张图没有点位」：这个方法在鼠标移动时被高频调用，抛异常会刷满日志
        List<MapMarker> list = File.Exists(path)
            ? JsonSerializer.Deserialize<List<MapMarker>>(File.ReadAllText(path)) ?? new()
            : new();
        _markerCache[mapKey] = list;
        return list;
    }

    /// <summary>数据更新后触发；应用层（位图缓存）订阅它清自己的缓存。</summary>
    public static event Action? CachesCleared;

    /// <summary>清除所有缓存（数据更新后调用，强制重新从磁盘加载）。</summary>
    public static void ClearCaches()
    {
        _markerCache.Clear();
        CachesCleared?.Invoke();
    }

    public static void LoadRoutes()
    {
        var path = Path.Combine(MapsDir, "routes.json");
        if (!File.Exists(path)) { Routes = new(); return; }
        try
        {
            Routes = JsonSerializer.Deserialize<List<RouteDef>>(File.ReadAllText(path)) ?? new();
        }
        catch { Routes = new(); }
    }

    public static void LoadPlaces()
    {
        var path = Path.Combine(MapsDir, "places.json");
        if (!File.Exists(path)) { Places = new(); return; }
        try
        {
            Places = JsonSerializer.Deserialize<List<Place>>(File.ReadAllText(path)) ?? new();
        }
        catch { Places = new(); }
    }

    public static void LoadDifficulty()
    {
        var path = Path.Combine(MapsDir, "difficulty.json");
        if (!File.Exists(path)) { Difficulty = new(); return; }
        try
        {
            Difficulty = JsonSerializer.Deserialize<DifficultyConfig>(File.ReadAllText(path)) ?? new();
        }
        catch { Difficulty = new(); }
    }

    /// <summary>从 maps/meta.json 加载地图清单（数据驱动）。</summary>
    /// <para>缺失或损坏时保留内置默认，保证应用可启动。新增场景自动进入
    /// MapOrder（页签/坐标画布随之自动适配）。</para>
    public static void LoadMapMeta()
    {
        MapOrder.Clear();
        foreach (var kv in MapOrderDefault) MapOrder[kv.Key] = kv.Value;
        _mapFile.Clear();
        _mapMeta.Clear();
        var path = Path.Combine(MapsDir, "meta.json");
        if (!File.Exists(path)) return;
        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, MapMeta>>(
                File.ReadAllText(path));
            if (dict == null || dict.Count == 0) return;
            MapOrder.Clear();
            foreach (var kv in dict)
            {
                if (kv.Value.Size <= 0) continue;
                MapOrder[kv.Key] = (string.IsNullOrEmpty(kv.Value.Name)
                    ? kv.Key : kv.Value.Name, kv.Value.Size);
                _mapMeta[kv.Key] = kv.Value;
                if (!string.IsNullOrEmpty(kv.Value.File))
                    _mapFile[kv.Key] = kv.Value.File;
            }
        }
        catch { /* meta.json 异常时维持内置默认 */ }
    }

    public static MapMeta? GetMapMeta(string mapKey)
        => _mapMeta.TryGetValue(mapKey, out var meta) ? meta : null;

    public static MapDisplayInfo? GetMapDisplay(string mapKey)
        => GetMapMeta(mapKey)?.Display;

    /// <summary>整图底图的实际文件路径（不存在返回 null）。解码交给应用层。</summary>
    public static string? MapImagePath(string mapKey)
    {
        // 底图文件名：优先 meta.json 的 file 字段（数据更新后为自动下载的
        // PNG），文件不存在时回退包内预置的 <scene>.jpg
        var path = Path.Combine(MapsDir,
            _mapFile.TryGetValue(mapKey, out var mf) ? mf : mapKey + ".jpg");
        if (File.Exists(path)) return path;
        var jpg = Path.Combine(MapsDir, mapKey + ".jpg");
        return File.Exists(jpg) ? jpg : null;
    }

    /// <summary>点位图标的实际文件路径（不存在返回 null）。解码交给应用层。</summary>
    public static string? IconPath(string name)
    {
        var path = Path.Combine(MapsDir, "icons", name + ".png");
        return File.Exists(path) ? path : null;
    }

    // ---------------- 探索记录 & 自定义标记 & 设置持久化 ----------------
    public static void LoadState()
    {
        // App.OnStartup 里已经读过一次（提权判定要用），这里不再重复读盘
        if (_stateLoaded) return;
        Collected.Clear();
        Starred.Clear();
        CustomMarkers.Clear();
        Settings = new AppSettings();
        // 旧数据迁移已经在 DataPaths 解析目录时做过，这里只负责读
        if (!File.Exists(DataFile)) { _stateLoaded = true; return; }
        try
        {
            var d = JsonSerializer.Deserialize<ExportData>(File.ReadAllText(DataFile));
            if (d != null) {
                Featured = d.Featured ?? new();
                foreach (var kv in d.Collected)
                    Collected[kv.Key] = new HashSet<long>(kv.Value);
                foreach (var kv in d.Starred ?? new())
                    Starred[kv.Key] = new HashSet<long>(kv.Value);
                CustomMarkers = d.CustomMarkers ?? new();
                if (d.Settings != null)
                    Settings = d.Settings;
                // 旧版 data.json 里更新地址为空时补上官方默认地址，绿色版用户不用手动配置
                if (string.IsNullOrWhiteSpace(Settings.UpdateManifestUrl))
                    Settings.UpdateManifestUrl = AppSettings.DefaultUpdateManifestUrl;
                // 鼠标穿透快捷键不允许为空，缺失或为空时回到默认 F8
                if (string.IsNullOrWhiteSpace(Settings.PassHotkey))
                    Settings.PassHotkey = "F8";
                ApplySavedVisibility();
            }
        }
        catch (Exception ex)
        {
            // 数据损坏时先留一份现场，再从空开始，避免下次保存把原文件彻底盖掉
            AppLog.Error("data", ex, "读取用户数据失败，已另存为 data.json.corrupt");
            try { File.Copy(DataFile, DataFile + ".corrupt", true); } catch { }
        }
        finally { _stateLoaded = true; }
    }

    public static void SaveState()
    {
        // 初始化没走完（例如 maps 缺失导致 LoadState 未执行）时不能落盘，
        // 否则会把内存里的默认设置写进 data.json，把用户记录冲掉。
        if (!_stateLoaded)
        {
            AppLog.Info("data", "状态尚未加载，跳过本次保存");
            return;
        }
        var dir = Path.GetDirectoryName(DataFile);
        try
        {
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        }
        catch (Exception ex)
        {
            AppLog.Error("data", ex, $"数据目录不可用，本次跳过保存：{dir}");
            return;
        }
        // 回写当前可见性到设置
        Settings.Visibility = new Dictionary<string, bool>(Visibility);
        var d = new ExportData
        {
            Featured = Featured,
            ExportedAt = DateTime.Now.ToString("O"),
            Collected = Collected.ToDictionary(kv => kv.Key, kv => kv.Value.ToList()),
            Starred = Starred.ToDictionary(kv => kv.Key, kv => kv.Value.ToList()),
            CustomMarkers = CustomMarkers,
            Settings = Settings,
        };

        string json = JsonSerializer.Serialize(d, new JsonSerializerOptions { WriteIndented = true });
        // 先写临时文件再替换，避免写一半崩溃把记录文件写坏；旧版本留一份 .bak
        string tmp = DataFile + ".tmp";
        // 目录只读、磁盘满、杀软锁文件都可能让落盘失败：只记日志，绝不把异常抛给调用方
        // （调用点遍布界面事件，抛出去会被全局处理器接住并弹提示，比丢一次保存更糟）
        try
        {
            try
            {
                if (File.Exists(DataFile)) File.Copy(DataFile, DataFile + ".bak", true);
            }
            catch { }
            // 资源管理器里给文件夹设「只读」会把只读属性继承给里面的文件，
            // 这时目录本身能写、File.Replace 却会报 Access denied —— 先把属性摘掉再写。
            ClearReadOnly(DataFile);
            ClearReadOnly(DataFile + ".bak");
            ClearReadOnly(tmp);
            File.WriteAllText(tmp, json, System.Text.Encoding.UTF8);
            if (File.Exists(DataFile)) File.Replace(tmp, DataFile, DataFile + ".bak");
            else File.Move(tmp, DataFile);
            try { File.Delete(tmp); } catch { }
        }
        catch (Exception ex)
        {
            AppLog.Error("data", ex, $"保存用户数据失败（可能是数据目录只读或磁盘空间不足）：{DataFile}");
            try { File.Delete(tmp); } catch { }
        }
    }

    public static void ToggleCollected(string mapKey, long id)
    {
        if (!Collected.TryGetValue(mapKey, out var set))
        {
            set = new HashSet<long>();
            Collected[mapKey] = set;
        }
        if (!set.Add(id)) set.Remove(id);
        SaveState();
    }

    public static bool IsCollected(string mapKey, long id) =>
        Collected.TryGetValue(mapKey, out var set) && set.Contains(id);

    public static void ToggleStarred(string mapKey, long id)
    {
        if (!Starred.TryGetValue(mapKey, out var set))
        {
            set = new HashSet<long>();
            Starred[mapKey] = set;
        }
        if (!set.Add(id)) set.Remove(id);
        SaveState();
    }

    public static bool IsStarred(string mapKey, long id) =>
        Starred.TryGetValue(mapKey, out var set) && set.Contains(id);

    public static bool IsVisible(MapMarker m)
    {
        // 有子类的点位：以子类（及物品）可见性为准，可独立于父级分类勾选；
        // 父级分类勾选仅作为「批量全选/全不选」操作，不应阻止单个子类的独立显示。
        if (m.Sub != 0)
        {
            if (Visibility.TryGetValue("t" + m.Cat + ":s" + m.Sub, out var s) && !s) return false;
            // 第三级（生活采集物品）
            if (m.Item != 0 && Visibility.TryGetValue("t" + m.Cat + ":s" + m.Sub + ":i" + m.Item, out var it) && !it) return false;
            return true;
        }
        // 无子类的点位：以父级分类可见性为准
        if (!Visibility.TryGetValue("t" + m.Cat, out var t) || !t) return false;
        return true;
    }
}


