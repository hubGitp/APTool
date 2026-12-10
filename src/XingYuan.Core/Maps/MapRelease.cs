using System.Text.Json;
using System.Text.Json.Nodes;

namespace XingYuan.Core.Maps;

/// <summary>发行输入清单里对一张图的预期：点位总数，以及其中带有限高度的个数。</summary>
public sealed record MapReleaseExpectation(string MapId, int Points, int Heights, bool AllowZeroHeights = false)
{
    public override string ToString() => $"{MapId} 点位 {Points} / 高度 {Heights}";
}

/// <summary>
/// 发行输入清单（<c>data/map/release-inputs.json</c>）：正式包里的地图必须与本次批准的输入一致。
/// 地图 JSON 的格式不动，预期值单独放这份清单；发布脚本与冒烟共用这里的校验入口，
/// 免得“脚本查哈希、程序查点位”两套规则各说各话。
/// </summary>
public static class MapRelease
{
    public const string FileName = "release-inputs.json";
    public const int SchemaVersion = 1;

    /// <summary>读清单；文件不在或结构不对抛 <see cref="MapSourceException"/>。</summary>
    public static IReadOnlyList<MapReleaseExpectation> Load(string path)
    {
        if (!File.Exists(path))
        {
            throw new MapSourceException("release-inputs-missing", path, "发行输入清单不存在");
        }

        return Parse(File.ReadAllText(path), path);
    }

    /// <summary>解析清单文本。</summary>
    public static IReadOnlyList<MapReleaseExpectation> Parse(string json, string origin = FileName)
    {
        if (JsonNode.Parse(json) is not JsonObject root)
        {
            throw new MapSourceException("release-inputs-bad", origin, "清单结构不对");
        }

        if (root["schema"]?.GetValue<int>() is not SchemaVersion)
        {
            throw new MapSourceException("release-inputs-bad", origin, $"清单 schema 必须是 {SchemaVersion}");
        }

        if (root["maps"] is not JsonArray maps || maps.Count == 0)
        {
            throw new MapSourceException("release-inputs-bad", origin, "清单里一个地图条目都没有");
        }

        var result = new List<MapReleaseExpectation>(maps.Count);
        foreach (var item in maps.OfType<JsonObject>())
        {
            var id = item["map"]?.GetValue<string>() ?? string.Empty;
            var points = item["points"]?.GetValue<int>() ?? -1;
            var heights = item["heights"]?.GetValue<int>() ?? -1;
            var allowZero = item["allowZeroHeights"]?.GetValue<bool>() ?? false;
            if (id.Length == 0)
            {
                throw new MapSourceException("release-inputs-bad", origin, "有条目缺 map");
            }

            if (points <= 0)
            {
                throw new MapSourceException("release-inputs-bad", origin, $"{id} 的 points 必须是正整数");
            }

            if (heights < 0 || heights > points)
            {
                throw new MapSourceException("release-inputs-bad", origin, $"{id} 的 heights 必须落在 0..points 之间");
            }

            // 零覆盖是合法结果，但必须被明确声明：没写清楚就当成数据丢了。
            if (heights == 0 && !allowZero)
            {
                throw new MapSourceException("release-inputs-bad", origin, $"{id} 声明零高度时必须显式写 allowZeroHeights");
            }

            result.Add(new MapReleaseExpectation(id, points, heights, allowZero));
        }

        if (result.Select(e => e.MapId).Distinct(StringComparer.Ordinal).Count() != result.Count)
        {
            throw new MapSourceException("release-inputs-bad", origin, "同一张图被声明了两次");
        }

        return result;
    }

    /// <summary>清单的确定性文本（冒烟与人工核对用）。</summary>
    public static string Build(IReadOnlyList<MapReleaseExpectation> expectations)
    {
        var maps = new JsonArray();
        foreach (var expected in expectations.OrderBy(e => e.MapId, StringComparer.Ordinal))
        {
            var item = new JsonObject
            {
                ["map"] = expected.MapId,
                ["points"] = expected.Points,
                ["heights"] = expected.Heights,
            };
            if (expected.AllowZeroHeights) item["allowZeroHeights"] = true;
            maps.Add(item);
        }

        var text = new JsonObject { ["schema"] = SchemaVersion, ["maps"] = maps }
            .ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
        return text.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    /// <summary>
    /// 按发行输入清单校验产物目录：清单哈希、地图标识、点位总数与有限高度数量。
    /// 返回问题列表（空 = 一致）。清单里没声明的产物（旧数据混入）、缺项、只剩少量高度都算不一致。
    /// </summary>
    public static IReadOnlyList<MapIssue> Verify(string outputRoot, IReadOnlyList<MapReleaseExpectation> expectations)
    {
        var issues = new List<MapIssue>(MapImporter.Verify(outputRoot));
        var declared = expectations.Select(e => e.MapId).ToHashSet(StringComparer.Ordinal);
        var published = PublishedIds(outputRoot);
        var publishedSet = published.ToHashSet(StringComparer.Ordinal);
        foreach (var extra in published.Where(id => !declared.Contains(id)))
        {
            issues.Add(new MapIssue("map-undeclared", extra, "产物里有、发行输入清单没声明（陈旧数据混入）"));
        }

        foreach (var expected in expectations.OrderBy(e => e.MapId, StringComparer.Ordinal))
        {
            if (!publishedSet.Contains(expected.MapId))
            {
                issues.Add(new MapIssue("map-missing", expected.MapId, "发行输入清单要这张图，发布清单里没有它"));
                continue;
            }

            MapPackage package;
            try
            {
                package = MapImporter.LoadPublished(outputRoot, expected.MapId);
            }
            catch (Exception ex) when (ex is MapSourceException or FileNotFoundException or DirectoryNotFoundException
                or JsonException or FormatException)
            {
                var code = ex is MapSourceException source ? source.Code : "package-missing";
                issues.Add(new MapIssue(code, expected.MapId,
                    $"发行输入清单要这张图，产物目录里拿不到一份完整且未漂移的（{ex.Message}）"));
                continue;
            }

            var heights = package.Points.Count(p => p.Y is not null);
            if (package.Points.Count != expected.Points)
            {
                issues.Add(new MapIssue("points-drift", expected.MapId,
                    $"点位 {package.Points.Count}，发行输入清单要求 {expected.Points}"));
            }

            if (expected.Heights == 0)
            {
                if (heights != 0)
                {
                    issues.Add(new MapIssue("height-drift", expected.MapId,
                        $"这张图声明零覆盖，产物却有 {heights} 个高度：数据来源换了"));
                }

                continue;
            }

            if (heights == 0)
            {
                issues.Add(new MapIssue("height-missing", expected.MapId,
                    $"发行输入清单要求 {expected.Heights} 个高度，产物一个都没有"));
            }
            else if (heights < expected.Heights)
            {
                issues.Add(new MapIssue("height-low", expected.MapId,
                    $"高度只剩 {heights} 个，发行输入清单要求 {expected.Heights}"));
            }
            else if (heights > expected.Heights)
            {
                issues.Add(new MapIssue("height-drift", expected.MapId,
                    $"高度 {heights} 个，发行输入清单要求 {expected.Heights}"));
            }
        }

        return issues;
    }

    /// <summary>产物清单里登记了哪些图；清单缺失或结构不对时返回空（那种情况由 <see cref="MapImporter.Verify"/> 报）。</summary>
    private static IReadOnlyList<string> PublishedIds(string outputRoot)
    {
        var manifestPath = Path.Combine(outputRoot, MapImporter.ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return [];
        }

        try
        {
            if (JsonNode.Parse(File.ReadAllText(manifestPath))?["maps"] is not JsonArray maps)
            {
                return [];
            }

            return maps.OfType<JsonObject>()
                .Select(map => map["map"]?.GetValue<string>() ?? string.Empty)
                .Where(id => id.Length > 0)
                .ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
