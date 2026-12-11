using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XingYuan.Core.Maps;

/// <summary>一次导入请求：源目录、产物目录、可选校正目录。</summary>
public sealed record MapImportRequest(string RawRoot, string OutputRoot, string? CorrectionsRoot = null);

/// <summary>单张图的导入结果。</summary>
public sealed record MapImportResult(
    string MapId, string OutputPath, string Sha256, MapPackage Package, IReadOnlyList<MapIssue> Warnings)
{
    public long Bytes => Encoding.UTF8.GetByteCount(Package.ToJsonText());

    public string Summary =>
        $"{MapId}: 点位 {Package.Points.Count} / 传送 {Package.Teleports.Count} / 区域 {Package.Regions.Count} / 导航面片 {Package.NavMesh.Count}" +
        (Warnings.Count > 0 ? $" / 警告 {Warnings.Count}" : string.Empty);
}

/// <summary>导入因校验失败而中止；<see cref="Issues"/> 至少一条是致命的。</summary>
public sealed class MapImportException(string mapId, IReadOnlyList<MapIssue> issues)
    : Exception($"{mapId}: {string.Join("; ", issues.Where(i => i.Fatal).Select(i => i.ToString()))}")
{
    public string MapId { get; } = mapId;

    public IReadOnlyList<MapIssue> Issues { get; } = issues;
}

/// <summary>
/// 源数据 → 产物的唯一入口。三条硬规矩：
/// 1. 产物只由源数据 + 校正决定，没有时间戳、没有随机、没有绝对路径（两次导入逐字节一致）；
/// 2. 校验先于写盘，有致命问题就一个文件都不写（不留半套产物）；
/// 3. 清单（<c>manifest.json</c>）记录产物哈希与源文件哈希，改没改、改的哪份，一眼能看出来。
/// </summary>
public static class MapImporter
{
    public const string ManifestFileName = "manifest.json";
    public const int ManifestSchemaVersion = 1;

    /// <summary>导入源目录下的所有图（按目录名排序）。</summary>
    public static IReadOnlyList<MapImportResult> Import(MapImportRequest request)
    {
        if (!Directory.Exists(request.RawRoot))
        {
            throw new MapSourceException("source-missing", request.RawRoot, "源目录不存在");
        }

        // 先全部读+校验，再统一写盘：中途失败不留半套产物。
        var staged = Preview(request);
        if (staged.Count == 0)
        {
            throw new MapSourceException("source-empty", request.RawRoot, "源目录下一个图目录都没有");
        }

        Directory.CreateDirectory(request.OutputRoot);
        foreach (var result in staged)
        {
            File.WriteAllText(result.OutputPath, result.Package.ToJsonText(), new UTF8Encoding(false));
        }

        File.WriteAllText(
            Path.Combine(request.OutputRoot, ManifestFileName), BuildManifest(staged), new UTF8Encoding(false));
        return staged;
    }

    /// <summary>只读不写：给定源目录，返回「导入会写出什么」，供断言与 dry-run 用。</summary>
    public static IReadOnlyList<MapImportResult> Preview(MapImportRequest request)
    {
        if (!Directory.Exists(request.RawRoot))
        {
            throw new MapSourceException("source-missing", request.RawRoot, "源目录不存在");
        }

        var mapIds = Directory.EnumerateDirectories(request.RawRoot)
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrEmpty(name))
            .OrderBy(name => name, StringComparer.Ordinal);

        return mapIds
            .Select(id => Prepare(Path.Combine(request.RawRoot, id!), id!, request.CorrectionsRoot, request.OutputRoot))
            .ToArray();
    }

    /// <summary>清单文本（确定性）。</summary>
    public static string BuildManifest(IReadOnlyList<MapImportResult> results)
    {
        var maps = new JsonArray();
        foreach (var result in results.OrderBy(r => r.MapId, StringComparer.Ordinal))
        {
            var sources = new JsonArray();
            foreach (var source in result.Package.Sources.OrderBy(s => s.Path, StringComparer.Ordinal))
            {
                sources.Add(new JsonObject
                {
                    ["path"] = source.Path,
                    ["sha256"] = source.Sha256,
                    ["bytes"] = source.Bytes,
                });
            }

            maps.Add(new JsonObject
            {
                ["map"] = result.MapId,
                ["name"] = result.Package.Name,
                ["file"] = result.MapId + ".json",
                ["sha256"] = result.Sha256,
                ["bytes"] = result.Bytes,
                ["points"] = result.Package.Points.Count,
                ["teleports"] = result.Package.Teleports.Count,
                ["regions"] = result.Package.Regions.Count,
                ["navmesh"] = result.Package.NavMesh.Count,
                ["sources"] = sources,
            });
        }

        var text = new JsonObject { ["schema"] = ManifestSchemaVersion, ["maps"] = maps }
            .ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
        return text.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    /// <summary>产物目录自检：清单在不在、每张图的字节是否与清单哈希一致。返回问题列表（空 = 一致）。</summary>
    public static IReadOnlyList<MapIssue> Verify(string outputRoot)
    {
        var manifestPath = Path.Combine(outputRoot, ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return [new MapIssue("manifest-missing", outputRoot, "产物目录里没有 manifest.json")];
        }

        if (JsonNode.Parse(File.ReadAllText(manifestPath)) is not JsonObject manifest ||
            manifest["maps"] is not JsonArray maps)
        {
            return [new MapIssue("manifest-bad", manifestPath, "清单结构不对")];
        }

        var issues = new List<MapIssue>();
        foreach (var item in maps)
        {
            if (item is not JsonObject map) continue;
            var file = map["file"]?.GetValue<string>() ?? string.Empty;
            var expected = map["sha256"]?.GetValue<string>() ?? string.Empty;
            var path = Path.Combine(outputRoot, file);
            if (!File.Exists(path))
            {
                issues.Add(new MapIssue("package-missing", file, "清单里有、产物目录里没有"));
                continue;
            }

            // 来源声明：说不清“这份产物从哪来”的清单不能当发布依据（发布脚本原来单独查这一条，现收到这里）。
            if (map["sources"] is not JsonArray { Count: > 0 })
            {
                issues.Add(new MapIssue("manifest-sources-missing", file, "清单缺少来源声明（sources）"));
            }

            var actual = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
            {
                issues.Add(new MapIssue("package-drift", file,
                    $"哈希与清单不一致（清单 {Short(expected)}，实到 {Short(actual)}）"));
            }
        }

        return issues;
    }

    /// <summary>校验并读取随包地图，解析的字节与校验的字节相同。</summary>
    public static MapPackage LoadPublished(string outputRoot, string mapId)
    {
        if (string.IsNullOrWhiteSpace(mapId) || mapId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || mapId is "." or ".." || mapId.Contains('/') || mapId.Contains('\\'))
            throw new FormatException("invalid map id");

        var file = mapId + ".json";
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(outputRoot, ManifestFileName)));
        var matches = (manifest?["maps"] as JsonArray)?.OfType<JsonObject>()
            .Where(map => map["map"]?.GetValue<string>() == mapId && map["file"]?.GetValue<string>() == file)
            .Take(2).ToArray();
        var path = Path.Combine(outputRoot, file);
        if (matches is not { Length: 1 })
            throw new MapSourceException("package-drift", path, "发布清单缺少唯一的地图条目");

        var bytes = File.ReadAllBytes(path);
        var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (matches[0]["sha256"]?.GetValue<string>() != actual)
            throw new MapSourceException("package-drift", path, "产物哈希与发布清单不一致");

        var package = MapPackage.Parse(System.Text.Encoding.UTF8.GetString(bytes), path);
        if (package.MapId != mapId)
            throw new MapSourceException("package-drift", path, "地图标识与发布清单不一致");
        return package;
    }
    /// <summary>读清单里的地区中文名；清单缺失或损坏时返回空表，界面回退显示编号。</summary>
    public static IReadOnlyDictionary<string, string> ReadMapNames(string outputRoot)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var path = Path.Combine(outputRoot, ManifestFileName);
        if (!File.Exists(path)) return names;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path))?["maps"] is not JsonArray maps) return names;
            foreach (var entry in maps.OfType<JsonObject>())
            {
                if (entry["map"]?.GetValue<string>() is not { Length: > 0 } id) continue;
                // 名字缺失不当作错误：回退成编号，至少还能选图
                names[id] = entry["name"]?.GetValue<string>() is { Length: > 0 } name ? name : id;
            }
        }
        catch (JsonException)
        {
            // 显示用数据，损坏就退回编号，别让地图页因为读不到名字而打不开
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
        return names;
    }


    /// <summary>从产物目录读回一张图。</summary>
    public static MapPackage Load(string outputRoot, string mapId)
    {
        var path = Path.Combine(outputRoot, mapId + ".json");
        if (!File.Exists(path)) throw new MapSourceException("source-missing", path, "产物不存在");
        return MapPackage.Parse(File.ReadAllText(path), mapId);
    }

    private static MapImportResult Prepare(string mapDir, string mapId, string? correctionsRoot, string outputRoot)
    {
        var package = MapSource.ReadDirectory(mapDir, mapId);
        if (!string.IsNullOrEmpty(correctionsRoot))
        {
            package = MapCorrection.LoadOrNone(correctionsRoot, mapId).Apply(package);
        }

        package = package.Normalize();
        var issues = MapValidator.Validate(package);
        if (issues.Any(i => i.Fatal))
        {
            throw new MapImportException(mapId, issues);
        }

        return new MapImportResult(
            mapId,
            Path.Combine(outputRoot, mapId + ".json"),
            package.Sha256Hex(),
            package,
            issues);
    }

    private static string Short(string hash) => hash.Length >= 8 ? hash[..8] : hash;
}
