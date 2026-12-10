using System.Text;
using System.Text.Json.Nodes;
using XingYuan.Core;
using XingYuan.Core.Maps;

/// <summary>
/// 2-1 地图数据管线断言：源目录 → 校验 → 修正 → 确定性产物 → 清单哈希校验。
/// 全部在临时目录里跑，不碰仓库内 data/map。
/// </summary>
internal static class MapAssertions
{
    public static void Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "xy-map-" + Guid.NewGuid().ToString("N"));
        try
        {
            RunCore(check, root);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* 清理失败无所谓 */ }
        }
    }

    private static void RunCore(Action<bool, string> check, string root)
    {
        var raw = Path.Combine(root, "raw");
        var outA = Path.Combine(root, "out-a");
        var outB = Path.Combine(root, "out-b");
        WriteFixture(raw);

        // 1. 两次导入必须字节一致（确定性是 2-1 的验收核心：排序 + 三位小数 + LF + 无时间戳）
        var a = MapImporter.Import(new MapImportRequest(raw, outA));
        var b = MapImporter.Import(new MapImportRequest(raw, outB));
        var fileA = Path.Combine(outA, "test-map.json");
        var fileB = Path.Combine(outB, "test-map.json");
        check(a.Count == 1 && a[0].MapId == "test-map", $"导入产出图 {a.Count} 张，图 id = {a.FirstOrDefault()?.MapId}");
        var bytesA = File.ReadAllBytes(fileA);
        var bytesB = File.ReadAllBytes(fileB);
        check(bytesA.SequenceEqual(bytesB), $"两次导入字节一致（{bytesA.Length} 字节）");
        check(!bytesA.Contains((byte)0xEF) || bytesA[..3].SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }) == false,
            "产物不带 BOM");
        check(a[0].Sha256 == b[0].Sha256 && a[0].Sha256 == Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytesA)),
            "结果里的 SHA-256 与落盘字节一致");
        check(a[0].Package.Points.Count == 4 && a[0].Package.Teleports.Count == 1 &&
              a[0].Package.Regions.Count == 2 && a[0].Package.NavMesh.Count == 1,
            $"产物点数 {a[0].Package.Points.Count} / 传送 {a[0].Package.Teleports.Count} / 区域 {a[0].Package.Regions.Count} / 导航面 {a[0].Package.NavMesh.Count}");
        check(a[0].Package.Points.All(p => p.X == Math.Round(p.X, 3) && p.Z == Math.Round(p.Z, 3)), "坐标一律三位小数");
        check(File.ReadAllText(fileA).Contains('\n') && !File.ReadAllText(fileA).Contains('\r'), "换行统一 LF");
        check(a[0].Package.Sources.Count == 5, $"记下 {a[0].Package.Sources.Count} 个源文件哈希");

        // 2. 清单自检：正常通过，产物被改一个字就报 package-drift
        check(MapImporter.Verify(outA).Count == 0, "清单与产物自检通过");
        check(MapImporter.LoadPublished(outA, a[0].MapId).MapId == a[0].MapId,
            "随包地图可在无原始测绘数据的产物目录内通过运行时校验");
        var text = Encoding.UTF8.GetString(bytesA);
        var tampered = text.Replace("100.123", "100.124", StringComparison.Ordinal);
        check(!string.Equals(text, tampered, StringComparison.Ordinal), "篡改样本确实改到了字节");
        File.WriteAllText(fileA, tampered, new UTF8Encoding(false));
        var drift = MapImporter.Verify(outA);
        var runtimeRejected = false;
        try { MapImporter.LoadPublished(outA, a[0].MapId); }
        catch (MapSourceException error) when (error.Code == "package-drift") { runtimeRejected = true; }
        check(runtimeRejected, "运行时拒绝清单通过后被修改的地图产物");
        check(drift.Any(i => i.Code == "package-drift"), $"改一个字符即报产物漂移（{string.Join(",", drift.Select(i => i.Code).Distinct())}）");
        File.WriteAllBytes(fileA, bytesA);
        check(MapImporter.Verify(outA).Count == 0, "还原字节后自检重新通过");

        // 清单必须写清来源：发布脚本原来单独查这一条，规则收进 Core 后也得继续管用
        var manifestPath = Path.Combine(outA, MapImporter.ManifestFileName);
        var manifestText = File.ReadAllText(manifestPath);
        File.WriteAllText(manifestPath,
            manifestText.Replace("\"sources\"", "\"sources-gone\"", StringComparison.Ordinal), new UTF8Encoding(false));
        var noSources = MapImporter.Verify(outA);
        File.WriteAllText(manifestPath, manifestText, new UTF8Encoding(false));
        check(noSources.Any(i => i.Code == "manifest-sources-missing"), "清单缺来源声明 → manifest-sources-missing");

        // 3. 目的地坐标：修正优先于源数据。删一个点、挪一个点、加一个点。
        var correction = new MapCorrection("test-map",
            Remove: ["p-chest"],
            Adjust: [new CorrectionAdjust("p-boss", 1.5, -2.25)],
            Add: [new MapPoint("p-new", MapPointKind.Poi, 33.3334, 44.4446, "补录点")]);
        var corrected = correction.Apply(a[0].Package);
        check(corrected.Points.All(p => p.Id != "p-chest"), "修正删点生效");
        var boss = corrected.Points.First(p => p.Id == "p-boss");
        var bossSrc = a[0].Package.Points.First(p => p.Id == "p-boss");
        check(Math.Abs(boss.X - (bossSrc.X + 1.5)) < 1e-9 && Math.Abs(boss.Z - (bossSrc.Z - 2.25)) < 1e-9, "修正挪点生效");
        var added = corrected.Points.First(p => p.Id == "p-new");
        check(added.X == 33.333 && added.Z == 44.445, $"修正加点生效且坐标四舍五入（{added.X},{added.Z}）");

        check(Throws<MapSourceException>(() => new MapCorrection("test-map", ["p-nope"], [], []).Apply(a[0].Package), "correction-unknown-id"),
            "修正指向不存在的点必须报 correction-unknown-id");
        check(Throws<MapSourceException>(() => new MapCorrection("test-map", [], [], [new MapPoint("p-boss", MapPointKind.Poi, 1, 1)]).Apply(a[0].Package), "correction-duplicate-add"),
            "修正加重复 id 必须报 correction-duplicate-add");

        // 4. 修正表落盘后由 Import 自动套用（corrections/<mapId>.json）
        var correctionsRoot = Path.Combine(root, "corrections");
        Directory.CreateDirectory(correctionsRoot);
        File.WriteAllText(Path.Combine(correctionsRoot, "test-map.json"), new JsonObject
        {
            ["schema"] = MapCorrection.SchemaVersion,
            ["map"] = "test-map",
            ["adjust"] = new JsonArray(new JsonObject { ["id"] = "p-boss", ["dx"] = 0, ["dz"] = 10 }),
        }.ToJsonString(), new UTF8Encoding(false));
        var outC = Path.Combine(root, "out-c");
        var withFix = MapImporter.Import(new MapImportRequest(raw, outC, correctionsRoot));
        check(withFix[0].Package.Points.First(p => p.Id == "p-boss").Z == a[0].Package.Points.First(p => p.Id == "p-boss").Z + 10,
            "导入时自动套用 corrections 目录里的修正表");

        // 5. 校验器：坏数据必须给出可定位的错误码
        check(Codes(Validate(Mutate(a[0].Package, pk => pk with { Points = [.. pk.Points, pk.Points[0]] }))).Contains("duplicate-id"),
            "重复 id → duplicate-id");
        check(Codes(Validate(Mutate(a[0].Package, pk => pk with { Points = [.. pk.Points, new MapPoint("p-far", MapPointKind.Poi, 999_999, 0)] }))).Contains("bad-coordinate"),
            "超范围坐标 → bad-coordinate");
        check(Codes(Validate(Mutate(a[0].Package, pk => pk with { Regions = [.. pk.Regions, new MapRegion("r-degenerate", MapRegionTag.Road, [new Vec2(0, 0), new Vec2(1, 1), new Vec2(2, 2)])] }))).Contains("polygon-degenerate"),
            "退化成一条线的多边形 → polygon-degenerate");
        check(Codes(Validate(Mutate(a[0].Package, pk => pk with { Regions = [.. pk.Regions, new MapRegion("r-thin", MapRegionTag.Road, [new Vec2(0, 0), new Vec2(1, 1)])] }))).Contains("polygon-too-few-points"),
            "顶点不足 → polygon-too-few-points");
        check(Codes(Validate(Mutate(a[0].Package, pk => pk with { Teleports = [.. pk.Teleports, new MapTeleport("t-orphan", "p-ghost", 1, 1)] }))).Contains("teleport-point-missing"),
            "传送锚点不存在 → teleport-point-missing");
        check(Codes(Validate(a[0].Package)).Count == 0, "样例数据零问题");

        // 6. 源目录兜底：空目录必须明确报 source-empty，而不是产出空图
        var emptyRaw = Path.Combine(root, "raw-empty");
        Directory.CreateDirectory(emptyRaw);
        check(Throws<MapSourceException>(() => MapImporter.Import(new MapImportRequest(emptyRaw, Path.Combine(root, "out-d"))), "source-empty"),
            "空源目录 → source-empty");
        check(Throws<MapSourceException>(() => MapSource.ReadDirectory(Path.Combine(raw, "test-map"), "other-map"), "map-id-mismatch"),
            "目录名与 map.json 里的 map 不一致 → map-id-mismatch");

        // 7. 产物 schema 兜底：坏 JSON 与不认识的 schema 都要拒
        check(Throws<MapSourceException>(() => MapPackage.Parse("{\"schema\":99}"), "schema-unsupported"), "不认识的 schema 版本被拒");
        check(Throws<MapSourceException>(() => MapPackage.Parse("不是 JSON"), "bad-json"), "坏 JSON 被拒");

        // 8. 区域语义查询：水/障碍压过可行走，路压过普通地面
        var pk = a[0].Package;
        check(MapGeometry.TagAt(pk, new Vec2(21, 21)) == MapRegionTag.Water, $"水体区域命中（{MapGeometry.TagAt(pk, new Vec2(21, 21))}）");
        check(MapGeometry.TagAt(pk, new Vec2(0, 55)) == MapRegionTag.Road, $"道路区域命中（{MapGeometry.TagAt(pk, new Vec2(0, 55))}）");
        check(MapGeometry.TagAt(pk, new Vec2(500, 500)) is null, "区域外返回空");
        var nearest = MapGeometry.NearestPoint(pk.Points, new Vec2(0, 1));
        check(nearest?.Id == "p-spawn", $"最近点检索命中 {nearest?.Id}");
    }

    private static MapPackage Mutate(MapPackage pk, Func<MapPackage, MapPackage> mutate) => mutate(pk);

    private static List<MapIssue> Validate(MapPackage pk) => [.. MapValidator.Validate(pk)];

    private static List<string> Codes(List<MapIssue> issues) => [.. issues.Select(i => i.Code).Distinct()];

    private static bool Throws<T>(Action action, string code) where T : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (T ex)
        {
            if (ex is MapSourceException source) return source.Code == code;
            if (ex is MapImportException import) return import.Issues.Any(i => i.Code == code);
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>造一张结构完整但很小的小号测试图：4 个点、1 个传送、2 个区域、1 块导航面。</summary>
    internal static void WriteFixture(string rawRoot)
    {
        var dir = Path.Combine(rawRoot, "test-map");
        Directory.CreateDirectory(dir);
        Write(dir, "map.json", new JsonObject
        {
            ["map"] = "test-map", ["name"] = "测试图", ["source"] = "self-survey",
        });
        Write(dir, "points.json", new JsonObject
        {
            ["points"] = new JsonArray(
                new JsonObject { ["id"] = "p-spawn", ["kind"] = "waypoint", ["x"] = 0.0004, ["z"] = 0, ["label"] = "家门口" },
                new JsonObject { ["id"] = "p-boss", ["kind"] = "boss", ["x"] = 100.1234567, ["z"] = -50.5 },
                new JsonObject { ["id"] = "p-chest", ["kind"] = "chest", ["x"] = 30, ["z"] = 30 },
                new JsonObject { ["id"] = "p-res", ["kind"] = "resource", ["x"] = -20, ["z"] = 12.5, ["label"] = "铁矿" }),
        });
        Write(dir, "teleports.json", new JsonObject
        {
            ["teleports"] = new JsonArray(
                new JsonObject { ["id"] = "t-spawn", ["pointId"] = "p-spawn", ["x"] = 0, ["z"] = 0, ["name"] = "回门口" }),
        });
        Write(dir, "regions.json", new JsonObject
        {
            ["regions"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = "r-water", ["kind"] = "water",
                    ["polygon"] = new JsonArray(Arr(20, 20), Arr(40, 20), Arr(40, 40), Arr(20, 40)),
                },
                new JsonObject
                {
                    ["id"] = "r-road", ["kind"] = "road",
                    ["polygon"] = new JsonArray(Arr(-10, 50), Arr(10, 50), Arr(10, 60), Arr(-10, 60)),
                }),
        });
        Write(dir, "navmesh.json", new JsonObject
        {
            ["navmesh"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = "n-field", ["kind"] = "walkable",
                    ["polygon"] = new JsonArray(Arr(-30, -30), Arr(60, -30), Arr(60, 60), Arr(-30, 60)),
                }),
        });
    }

    private static JsonArray Arr(double x, double z) => new(x, z);

    private static void Write(string dir, string name, JsonObject node) =>
        File.WriteAllText(Path.Combine(dir, name), node.ToJsonString(), new UTF8Encoding(false));
}