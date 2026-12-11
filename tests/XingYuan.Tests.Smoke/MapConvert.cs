using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using XingYuan.Core.Maps;

/// <summary>
/// 外部参考产品（星原地图助手）的地图数据 → 本仓库地图包的一次性转换（C1）。
/// 输入：<c>&lt;src&gt;/meta.json</c>（每张图的名称/尺寸/瓦片规格/根目录）、<c>&lt;src&gt;/categories.json</c>（分类树）、
/// <c>&lt;src&gt;/&lt;id&gt;.json</c>（点位数组）、<c>&lt;src&gt;/tiles/&lt;id&gt;/&lt;哈希&gt;/</c>、<c>&lt;src&gt;/match/&lt;id&gt;.&lt;哈希&gt;.jpg</c>。
/// 输出：<c>&lt;out&gt;/raw/&lt;id&gt;/{map,points,teleports,regions,navmesh}.json</c>（米制，走既有导入器）、
/// <c>&lt;out&gt;/display/&lt;id&gt;.json</c>（底图像素，走画布）、<c>&lt;out&gt;/tiles|match</c>（底图素材）、
/// <c>&lt;out&gt;/&lt;id&gt;.json</c> + <c>&lt;out&gt;/manifest.json</c>（既有导入器的产物）。
/// 所有产物只由输入决定：同一份输入跑两次逐字节一致。
/// </summary>
internal static class MapConvert
{
    public const string MetaFile = "meta.json";
    public const string CategoriesFile = "categories.json";
    public const string RawDirName = "raw";
    public const string DisplayDirName = "display";
    public const string TilesDirName = "tiles";
    public const string MatchDirName = "match";
    public const string IconsDirName = "icons";

    /// <summary>写进 <c>map.json</c> 的 source：一眼看出这批数据是转换来的，不是自测测绘的。</summary>
    public const string SourceName = "starmap-assistant";

    /// <summary>外部数据的分类 id → 本仓库点位类型。其余分类一律 poi。</summary>
    public static MapPointKind KindOf(int category) => category switch
    {
        1 => MapPointKind.Waypoint,
        3 => MapPointKind.Boss,
        4 or 16 => MapPointKind.Chest,
        7 or 10 => MapPointKind.Resource,
        _ => MapPointKind.Poi,
    };

    /// <summary><c>--only 100,101</c> → <c>["100","101"]</c>；不传（null）表示全部。</summary>
    public static IReadOnlyList<string> ParseOnly(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        return text
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>执行一次转换。<paramref name="request"/>.CopyTiles 为 false 时跳过瓦片与底图拷贝。</summary>
    public static MapConvertResult Run(MapConvertRequest request)
    {
        var source = Path.GetFullPath(request.SourceRoot);
        if (!Directory.Exists(source))
        {
            throw new MapSourceException("source-missing", request.SourceRoot, "源目录不存在");
        }

        var meta = ReadObject(Path.Combine(source, MetaFile), MetaFile);
        var categories = ReadCategories(Path.Combine(source, CategoriesFile));
        var ids = SelectIds(meta, request.Only);
        // 站点快照只用来补点位高度（wy）：不传就全部落成「高度未知」，其余行为一律不变。
        var sites = request.SiteSnapshot is { Length: > 0 } snapshotPath
            ? MapSiteSnapshot.Load(Path.GetFullPath(snapshotPath))
            : MapSiteSnapshot.Empty;


        var outputRoot = Path.GetFullPath(request.OutputRoot);
        var rawRoot = Path.Combine(outputRoot, RawDirName);
        var displayRoot = Path.Combine(outputRoot, DisplayDirName);
        Directory.CreateDirectory(rawRoot);
        Directory.CreateDirectory(displayRoot);

        var icons = new SortedSet<string>(StringComparer.Ordinal);
        var maps = new List<MapConvertMap>(ids.Count);
        foreach (var id in ids)
        {
            maps.Add(ConvertOne(request, source, outputRoot, rawRoot, displayRoot, meta, categories, sites, icons, id));
        }

        // 图标：外部图标的文件名就是点位里的 icon 名，按名字搬进导入根，界面才能画出真图标。
        var iconDir = Path.Combine(outputRoot, IconsDirName);
        var iconFiles = 0;
        var missingIcons = new List<string>();
        foreach (var name in icons)
        {
            var iconSource = Path.Combine(source, IconsDirName, name + ".png");
            if (!File.Exists(iconSource))
            {
                missingIcons.Add(name);
                continue;
            }

            Directory.CreateDirectory(iconDir);
            File.Copy(iconSource, Path.Combine(iconDir, name + ".png"), overwrite: true);
            iconFiles++;
        }

        // 内置路线：源 routes.json 按图压平（点位 id 与展示层同一套编号），产物与 display/ 同级。
        var routes = MapRoutes.Run(source, outputRoot, displayRoot, ids);
        // 最后统一交给既有导入器：raw 五文件 → 地图包 + 清单（含哈希）。它按目录名排序，整批一次写完。
        var imported = MapImporter.Import(new MapImportRequest(rawRoot, outputRoot));
        return new MapConvertResult(
            maps, imported, rawRoot, displayRoot, Path.Combine(outputRoot, MapImporter.ManifestFileName),
            iconDir, iconFiles, missingIcons, routes);
    }

    private static MapConvertMap ConvertOne(
        MapConvertRequest request,
        string source, string outputRoot, string rawRoot, string displayRoot,
        JsonObject meta, IReadOnlyList<MapDisplayCategory> categories, MapSiteSnapshot sites, ISet<string> icons, string id)
    {
        if (meta[id] is not JsonObject entry)
        {
            throw new MapSourceException("bad-json", id, $"{MetaFile} 里的图条目不是对象");
        }

        var name = OptionalText(entry, "name");
        if (string.IsNullOrEmpty(name))
        {
            throw new MapSourceException("bad-json", id, $"{MetaFile} 里缺 name");
        }

        var size = OptionalInt(entry, "size") ?? 0;
        var markersFile = OptionalText(entry, "markers") ?? id + ".json";
        var tiles = ReadTiles(entry, id);
        var markers = ReadMarkers(Path.Combine(source, markersFile), id);
        // 点位自带的图标名先收全，等所有图都转完再一次性搬，避免重复拷同一张。
        foreach (var marker in markers)
        {
            if (!string.IsNullOrEmpty(marker.Icon)) icons.Add(marker.Icon);
        }

        // 1) raw 五文件（米制）：点位的 x/z 取原数据的 wx/wz，label 取点位名，id 用原点位 id。
        var mapDir = Path.Combine(rawRoot, id);
        Directory.CreateDirectory(mapDir);
        WriteText(Path.Combine(mapDir, MapSource.MetaFile), JsonText(new JsonObject
        {
            ["map"] = id,
            ["name"] = name,
            ["source"] = SourceName,
        }));

        var points = new JsonArray();
        var teleports = new JsonArray();
        var heights = new double?[markers.Count];
        var heightPoints = 0;
        var heightSkipped = 0;
        for (var i = 0; i < markers.Count; i++)
        {
            var marker = markers[i];
            // 高度只能靠站点快照按 sid 关联：命中且坐标对得上才采纳，否则留空（界面显示「高度未知」）。
            switch (sites.Match(marker.Sid, marker.WorldX, marker.WorldZ, out var height))
            {
                case SiteMatch.Height:
                    heights[i] = MapPackage.Round(height!.Value);
                    heightPoints++;
                    break;
                case SiteMatch.Coordinate:
                    heightSkipped++;
                    break;
            }

            var kind = KindOf(marker.Category);
            var point = new JsonObject
            {
                ["id"] = marker.Id,
                ["kind"] = MapPackage.ToName(kind),
                ["x"] = marker.WorldX,
                ["z"] = marker.WorldZ,
            };
            if (marker.Name.Length > 0) point["label"] = marker.Name;
            if (heights[i] is { } pointY) point["y"] = pointY;
            points.Add(point);

            // 2) 只有星脉传送点（分类 1 → waypoint）进传送表：其余分类不是可传送锚点。
            if (kind != MapPointKind.Waypoint) continue;
            var teleport = new JsonObject
            {
                ["id"] = "tp-" + marker.Id,
                ["pointId"] = marker.Id,
                ["x"] = marker.WorldX,
                ["z"] = marker.WorldZ,
            };
            if (marker.Name.Length > 0) teleport["name"] = marker.Name;
            if (heights[i] is { } teleportY) teleport["y"] = teleportY;
            teleports.Add(teleport);
        }

        WriteText(Path.Combine(mapDir, MapSource.PointsFile), JsonText(new JsonObject { ["points"] = points }));
        WriteText(Path.Combine(mapDir, MapSource.TeleportsFile), JsonText(new JsonObject { ["teleports"] = teleports }));
        // 外部数据没有区域/导航面：给空数组形状，导入器会照常接受（这三个文件是可选的）。
        WriteText(Path.Combine(mapDir, MapSource.RegionsFile), JsonText(new JsonObject { ["regions"] = new JsonArray() }));
        WriteText(Path.Combine(mapDir, MapSource.NavMeshFile), JsonText(new JsonObject { ["navmesh"] = new JsonArray() }));

        // 3) 展示层（底图像素）：x/y 用原数据的 x/y，wx/wz 照抄，两张表靠点位 id 对齐。
        var displayMarkers = new List<MapDisplayMarker>(markers.Count);
        for (var i = 0; i < markers.Count; i++)
        {
            var marker = markers[i];
            displayMarkers.Add(new MapDisplayMarker(
                marker.Id, marker.Category, marker.Sub, marker.Name,
                marker.X, marker.Y, marker.WorldX, marker.WorldZ,
                marker.Icon, marker.Note, marker.Sid, heights[i], marker.Item));
        }

        var display = new MapDisplayLayer(id, name, size, tiles, categories, displayMarkers);
        var displayBytes = display.ToJsonBytes();
        var displayPath = Path.Combine(displayRoot, id + ".json");
        Directory.CreateDirectory(displayRoot);
        File.WriteAllBytes(displayPath, displayBytes);

        // 4) 底图素材：瓦片整棵目录 + match 里那张 jpg。
        var tileFiles = 0;
        long tileBytes = 0;
        string? matchFile = null;
        if (request.CopyTiles)
        {
            var tileSource = Path.Combine(source, TilesDirName, id, tiles.Root.Split('/')[^1]);
            if (!Directory.Exists(tileSource))
            {
                throw new MapSourceException("source-missing", id, $"瓦片目录不存在：{Relative(source, tileSource)}");
            }

            tileFiles = CopyDirectory(tileSource, Path.Combine(outputRoot, TilesDirName, id, tiles.Root.Split('/')[^1]), out tileBytes);

            var declared = OptionalText(entry, "file")
                           ?? ((entry["match"] as JsonObject) is { } match ? OptionalText(match, "file") : null);
            if (!string.IsNullOrEmpty(declared))
            {
                var matchSource = Path.Combine(source, declared.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(matchSource))
                {
                    throw new MapSourceException("source-missing", id, $"底图不存在：{declared}");
                }

                var matchTargetDir = Path.Combine(outputRoot, MatchDirName);
                Directory.CreateDirectory(matchTargetDir);
                matchFile = Path.GetFileName(matchSource);
                File.Copy(matchSource, Path.Combine(matchTargetDir, matchFile), overwrite: true);
            }
        }

        return new MapConvertMap(
            id, name, markers.Count, points.Count, teleports.Count, categories.Count,
            tileFiles, tileBytes, matchFile, displayPath, displayBytes.Length, heightPoints, heightSkipped);
    }

    /// <summary>meta 里的瓦片规格（tileSize/levels/grid 取原值），但 root 换成本仓库导入根的相对路径。</summary>
    private static MapTileSet ReadTiles(JsonObject entry, string id)
    {
        if (entry["display"] is not JsonObject display)
        {
            throw new MapSourceException("bad-json", id, $"{MetaFile} 里缺 display（瓦片规格）");
        }

        var declared = OptionalText(display, "root") ?? string.Empty;
        var hash = OptionalText(display, "hash")
                   ?? declared.Replace('\\', '/').TrimEnd('/').Split('/')[^1];
        if (string.IsNullOrEmpty(hash))
        {
            throw new MapSourceException("bad-json", id, $"{MetaFile} 里 display 既没有 hash 也没有 root");
        }

        var tiles = new MapTileSet(
            $"{TilesDirName}/{id}/{hash}",
            OptionalInt(display, "tileSize") ?? 0,
            OptionalInt(display, "levels") ?? 0,
            OptionalInt(display, "grid") ?? 0).Normalize();
        if (!tiles.IsValid)
        {
            throw new MapSourceException("bad-json", id,
                $"瓦片规格不合法（tileSize={tiles.TileSize} levels={tiles.Levels} grid={tiles.Grid}）：{tiles}");
        }

        return tiles;
    }

    private static IReadOnlyList<MapDisplayCategory> ReadCategories(string path)
    {
        if (!File.Exists(path))
        {
            throw new MapSourceException("source-missing", CategoriesFile, "缺分类树文件");
        }

        if (ParseJson(File.ReadAllBytes(path), CategoriesFile) is not JsonArray array)
        {
            throw new MapSourceException("bad-json", CategoriesFile, "根不是数组");
        }

        var categories = new List<MapDisplayCategory>(array.Count);
        foreach (var item in array)
        {
            if (item is not JsonObject category)
            {
                throw new MapSourceException("bad-json", CategoriesFile, "分类数组里有非对象项");
            }

            var subs = new List<MapDisplayCategory>();
            if (category["subcategories"] is JsonArray subArray)
            {
                foreach (var subItem in subArray)
                {
                    if (subItem is not JsonObject sub)
                    {
                        throw new MapSourceException("bad-json", CategoriesFile, "subcategories 里有非对象项");
                    }

                    // 第三级「细项」只有生活采集那一支带：没有 items 的子分类给空表，树里就不画第三级
                    var items = new List<MapDisplayCategory>();
                    if (sub["items"] is JsonArray itemArray)
                    {
                        foreach (var itemNode in itemArray)
                        {
                            if (itemNode is not JsonObject leaf)
                            {
                                throw new MapSourceException("bad-json", CategoriesFile, "items 里有非对象项");
                            }

                            items.Add(new MapDisplayCategory(
                                OptionalInt(leaf, "id") ?? 0, OptionalText(leaf, "name") ?? string.Empty,
                                OptionalText(leaf, "icon"), [], []));
                        }
                    }

                    subs.Add(new MapDisplayCategory(
                        OptionalInt(sub, "id") ?? 0, OptionalText(sub, "name") ?? string.Empty,
                        OptionalText(sub, "icon"), [], items));
                }
            }

            categories.Add(new MapDisplayCategory(
                OptionalInt(category, "id") ?? 0,
                OptionalText(category, "name") ?? string.Empty,
                OptionalText(category, "icon"),
                subs,
                []));
        }

        return categories;
    }

    private static List<SourceMarker> ReadMarkers(string path, string id)
    {
        if (!File.Exists(path))
        {
            throw new MapSourceException("source-missing", id, $"缺点位文件 {Path.GetFileName(path)}");
        }

        if (ParseJson(File.ReadAllBytes(path), id) is not JsonArray array)
        {
            throw new MapSourceException("bad-json", id, "点位文件的根不是数组");
        }

        var markers = new List<SourceMarker>(array.Count);
        foreach (var item in array)
        {
            if (item is not JsonObject marker)
            {
                throw new MapSourceException("bad-json", id, "点位数组里有非对象项");
            }

            var pointId = IdText(marker);
            if (pointId.Length == 0)
            {
                throw new MapSourceException("bad-json", id, "有点位缺 id");
            }

            markers.Add(new SourceMarker(
                pointId,
                OptionalInt(marker, "t") ?? 0,
                OptionalInt(marker, "sub") ?? 0,
                OptionalText(marker, "n") ?? string.Empty,
                RequiredNumber(marker, "x", id, pointId),
                RequiredNumber(marker, "y", id, pointId),
                RequiredNumber(marker, "wx", id, pointId),
                RequiredNumber(marker, "wz", id, pointId),
                OptionalText(marker, "icon"),
                OptionalText(marker, "d"),
                SidText(marker),
                OptionalInt(marker, "it") ?? 0));
        }

        if (markers.Count == 0)
        {
            throw new MapSourceException("source-empty", id, $"点位为空（{Path.GetFileName(path)} 是空数组）");
        }

        return markers;
    }

    /// <summary>meta.json 里要转哪几张图：默认全部，给 --only 时只转点名的那些；点名了却没有就报错。</summary>
    private static List<string> SelectIds(JsonObject meta, IReadOnlyList<string> only)
    {
        if (only.Count == 0)
        {
            var all = meta.Select(pair => pair.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
            if (all.Count == 0)
            {
                throw new MapSourceException("source-empty", MetaFile, "meta.json 里一张图都没有");
            }

            return all;
        }

        var missing = only.Where(id => meta[id] is null).ToArray();
        if (missing.Length > 0)
        {
            throw new MapSourceException("source-missing", MetaFile, $"没有这几张图：{string.Join(",", missing)}");
        }

        return only.OrderBy(id => id, StringComparer.Ordinal).ToList();
    }

    private static int CopyDirectory(string source, string target, out long bytes)
    {
        var count = 0;
        bytes = 0;
        var files = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal);
        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(source, file).Replace('\\', '/');
            var destination = Path.Combine(target, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            bytes += new FileInfo(file).Length;
            File.Copy(file, destination, overwrite: true);
            count++;
        }

        return count;
    }

    /// <summary>确定性 JSON 文本：缩进 2 空格、中文不转义、LF 换行、结尾一个换行。</summary>
    public static string JsonText(JsonNode node) => node
        .ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        })
        .Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

    private static void WriteText(string path, string text) =>
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes(text));

    private static JsonObject ReadObject(string path, string origin)
    {
        if (!File.Exists(path))
        {
            throw new MapSourceException("source-missing", origin, "文件不存在");
        }

        return ParseJson(File.ReadAllBytes(path), origin) as JsonObject
               ?? throw new MapSourceException("bad-json", origin, "根不是对象");
    }

    private static JsonNode? ParseJson(byte[] bytes, string origin)
    {
        try
        {
            return JsonNode.Parse(Encoding.UTF8.GetString(bytes));
        }
        catch (JsonException ex)
        {
            throw new MapSourceException("bad-json", origin, ex.Message);
        }
    }

    /// <summary>点位 id 可能是数字也可能是字符串：两种都收，统一成字符串（两张表按它对齐）。</summary>
    private static string IdText(JsonObject marker)
    {
        if (marker["id"] is not JsonValue value)
        {
            return string.Empty;
        }

        if (value.TryGetValue<string>(out var text)) return text;
        if (value.TryGetValue<int>(out var number)) return number.ToString(CultureInfo.InvariantCulture);
        if (value.TryGetValue<double>(out var real)) return ((long)real).ToString(CultureInfo.InvariantCulture);
        return string.Empty;
    }

    /// <summary>sid 与 id 同源，可能是字符串也可能是数字：两种都收，否则高度会静默丢掉。</summary>
    private static string? SidText(JsonObject marker)
    {
        if (marker["sid"] is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<string>(out var text)) return string.IsNullOrWhiteSpace(text) ? null : text;
        if (value.TryGetValue<int>(out var number)) return number.ToString(CultureInfo.InvariantCulture);
        if (value.TryGetValue<double>(out var real)) return ((long)real).ToString(CultureInfo.InvariantCulture);
        return null;
    }

    private static double RequiredNumber(JsonObject obj, string key, string origin, string pointId)
    {
        if (obj[key] is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number))
        {
            return number;
        }

        throw new MapSourceException("bad-json", origin, $"点位 {pointId} 缺 {key}");
    }

    private static int? OptionalInt(JsonObject obj, string key)
    {
        if (obj[key] is not JsonValue value) return null;
        if (value.TryGetValue<int>(out var number)) return number;
        return value.TryGetValue<double>(out var real) ? (int)Math.Round(real) : null;
    }

    private static string? OptionalText(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string Relative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace('\\', '/');

    private sealed record SourceMarker(
        string Id, int Category, int Sub, string Name,
        double X, double Y, double WorldX, double WorldZ,
        string? Icon, string? Note, string? Sid, int Item = 0);
}

/// <summary>一次转换请求：外部 maps 目录 → 本仓库导入根。</summary>
internal sealed record MapConvertRequest(
    string SourceRoot,
    string OutputRoot,
    IReadOnlyList<string> Only,
    bool CopyTiles,
    string? SiteSnapshot = null)
{
    public static MapConvertRequest Create(string source, string output, string? only, bool copyTiles, string? siteSnapshot = null) =>
        new(source, output, MapConvert.ParseOnly(only), copyTiles, siteSnapshot);
}

/// <summary>单张图的转换结果。</summary>
internal sealed record MapConvertMap(
    string MapId,
    string Name,
    int Markers,
    int Points,
    int Teleports,
    int Categories,
    int TileFiles,
    long TileBytes,
    string? MatchFile,
    string DisplayPath,
    int DisplayBytes,
    int HeightPoints,
    int HeightSkipped)
{
    public string Summary
    {
        get
        {
            var skipped = HeightSkipped > 0 ? $"（坐标对不上跳过 {HeightSkipped}）" : string.Empty;
            return string.Create(CultureInfo.InvariantCulture,
                $"转换 {MapId} {Name}：点位 {Points} / 传送 {Teleports} / 展示点 {Markers} / 分类 {Categories} / " +
                $"带高度 {HeightPoints}{skipped} / " +
                $"瓦片 {TileFiles} 张（{TileBytes / 1048576.0:0.0} MB）/ 底图 {MatchFile ?? "未拷"}");
        }
    }
}

/// <summary>整批转换结果：每张图的转换摘要 + 既有导入器的产物摘要。</summary>
internal sealed record MapConvertResult(
    IReadOnlyList<MapConvertMap> Maps,
    IReadOnlyList<MapImportResult> Imported,
    string RawRoot,
    string DisplayRoot,
    string ManifestPath,
    string IconDir,
    int IconFiles,
    IReadOnlyList<string> MissingIcons,
    MapRoutesResult Routes)
{
    public string IconSummary => MissingIcons.Count == 0
        ? string.Create(CultureInfo.InvariantCulture, $"图标 {IconFiles} 张（{IconDir}）")
        : string.Create(CultureInfo.InvariantCulture,
            $"图标 {IconFiles} 张（{IconDir}），缺 {MissingIcons.Count} 张：{string.Join(",", MissingIcons.ToArray())}");

    /// <summary>整批的带高度点数（门禁核对用：真数据应为 6825 / 8423）。</summary>
    public int HeightPoints => Maps.Sum(map => map.HeightPoints);

    /// <summary>整批因为 sid 坐标对不上而放弃高度的点数。</summary>
    public int HeightSkipped => Maps.Sum(map => map.HeightSkipped);

    /// <summary>整批点位数（不含传送表）。</summary>
    public int PointCount => Maps.Sum(map => map.Points);

    public string HeightSummary
    {
        get
        {
            var skipped = HeightSkipped > 0 ? $"（坐标对不上跳过 {HeightSkipped}）" : string.Empty;
            return string.Create(CultureInfo.InvariantCulture, $"带高度 {HeightPoints}/{PointCount}{skipped}");
        }
    }
}
