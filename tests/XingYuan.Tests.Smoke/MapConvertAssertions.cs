using System.Text;
using System.Text.Json.Nodes;
using XingYuan.Core.Maps;

/// <summary>
/// C1 地图浏览与瓦片底图断言：外部数据转换（幂等 + 米制/像素双表按 id 对齐）、瓦片规格、
/// 缩放选档、可见瓦片裁剪、滚轮锚点、点位命中、展示层往返与筛选。
/// 夹具全部现造在临时目录里，不依赖外部参考产品那份数据（CI 上没有它）。
/// </summary>
internal static class MapConvertAssertions
{
    /// <summary>夹具图的底图边长（像素），与 meta.json 的 size 一致。</summary>
    private const int MapSize = 4096;

    private const int ViewWidth = 800;
    private const int ViewHeight = 600;

    public static void Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "xy-convert-" + Guid.NewGuid().ToString("N"));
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
        var source = Path.Combine(root, "source");
        WriteFixture(source);

        // 1) 命令行参数与分类映射
        check(MapConvert.ParseOnly("100, 200 ,100").SequenceEqual(new[] { "100", "200" }),
            "只转名单去重且保序");
        check(MapConvert.ParseOnly(null).Count == 0 && MapConvert.ParseOnly("  ").Count == 0,
            "不传名单表示全部；空白等于没传");
        check(MapConvert.KindOf(1) == MapPointKind.Waypoint
              && MapConvert.KindOf(3) == MapPointKind.Boss
              && MapConvert.KindOf(4) == MapPointKind.Chest
              && MapConvert.KindOf(16) == MapPointKind.Chest
              && MapConvert.KindOf(7) == MapPointKind.Resource
              && MapConvert.KindOf(10) == MapPointKind.Resource
              && MapConvert.KindOf(5) == MapPointKind.Poi,
            "外部分类映射到点位类型（传送/首领/宝箱/采集/其余一律 poi）");

        // 2) 瓦片规格：0 级拼起来必须正好等于底图边长，换级不跳位靠这个成立
        var tilesJson = JsonNode.Parse("""{"root":"tiles\\100\\abc123\\","tileSize":512,"levels":3,"grid":8}""");
        check(MapTileSet.TryParse(tilesJson, out var tiles, out var reason) && tiles.IsValid && reason.Length == 0,
            $"瓦片规格读得懂，根路径反斜杠被规整（{tiles}）");
        check(tiles.Root == "tiles/100/abc123"
              && tiles.TileSizeAt(0) == 512 && tiles.TileSizeAt(1) == 256 && tiles.TileSizeAt(2) == 128
              && tiles.MapSizeAt(0) == MapSize && tiles.Coverage == 512,
            "每升一级瓦片边长减半，0 级拼起来正好是底图边长");
        check(tiles.TilePath(2, 3, 5) == "tiles/100/abc123/2/3_5.jpg",
            $"瓦片路径形态 = 根/级/行_列（{tiles.TilePath(2, 3, 5)}）");
        check(!MapTileSet.TryParse(JsonNode.Parse("""{"root":"x","tileSize":512,"levels":0,"grid":8}"""), out _, out var badReason)
              && badReason == "tiles-invalid",
            $"级数非法的规格被拒绝（{badReason}）");
        check(!MapTileSet.TryParse(null, out _, out var missingReason) && missingReason == "tiles-missing",
            $"没有瓦片规格时给出明确说法（{missingReason}）");

        // 3) 选档：让瓦片像素与屏幕像素尽量 1:1
        check(MapCanvasMath.SelectLevel(1, 3) == 0
              && MapCanvasMath.SelectLevel(0.5, 3) == 1
              && MapCanvasMath.SelectLevel(0.25, 3) == 2,
            "缩放 1 / 0.5 / 0.25 对应 0 / 1 / 2 级");
        check(MapCanvasMath.SelectLevel(0.9, 3) == 0 && MapCanvasMath.SelectLevel(0.1, 3) == 2
              && MapCanvasMath.SelectLevel(4, 3) == 0,
            "选档夹在级数区间内，不会越界");
        check(MapCanvasMath.SelectLevel(0.01, 1) == 0, "只有一级底图时恒用 0 级");

        // 4) 可见瓦片：cover 铺满 vs 放大到 1:1
        var visible = new List<MapTileRef>();
        var cover = Math.Max((double)ViewWidth / MapSize, (double)ViewHeight / MapSize);
        var fit = MapView.Fit(MapSize, ViewWidth, ViewHeight);
        check(Math.Abs(fit.Zoom - cover) < 1e-9, $"初始视口按 cover 缩放，底图盖满窗口（{fit.Zoom:0.####}）");
        var fitCount = MapCanvasMath.VisibleTiles(fit, tiles, MapSize, ViewWidth, ViewHeight, visible);
        var fitLevel = MapCanvasMath.SelectLevel(fit.Zoom, tiles.Levels);
        var fitScreen = tiles.Coverage * fit.Zoom;
        var expectCols = (int)Math.Ceiling(ViewWidth / fitScreen);
        var expectRows = (int)Math.Ceiling(ViewHeight / fitScreen);
        check(fitCount == expectCols * expectRows && visible.All(t => t.Level == fitLevel),
            $"铺满视口时只画视口内的 {expectCols}×{expectRows} 片（{fitCount} 片，{fitLevel} 级）");
        check(visible[0].ScreenX <= 0.001 && visible[0].ScreenY <= 0.001
              && visible.Max(t => t.ScreenX + t.ScreenSize) >= ViewWidth - 0.001
              && visible.Max(t => t.ScreenY + t.ScreenSize) >= ViewHeight - 0.001,
            "铺满后瓦片盖住整个视口，四边都不露白");

        // 4b) 视口夹紧：缩小不破 cover，拖出边界会被夹回图内
        check(Math.Abs(new MapView(2048, 2048, 0.05).Constrain(MapSize, ViewWidth, ViewHeight).Zoom - cover) < 1e-9,
            "缩小到底也停在 cover，底图不会缩出白边");
        var dragged = new MapView(-5000, -5000, cover * 4).Constrain(MapSize, ViewWidth, ViewHeight);
        check(Math.Abs(dragged.CenterX - ViewWidth / 2.0 / dragged.Zoom) < 0.001
              && Math.Abs(dragged.CenterY - ViewHeight / 2.0 / dragged.Zoom) < 0.001,
            $"拖出边界时视口被夹在地图内（中心 {dragged.CenterX:0.#},{dragged.CenterY:0.#}）");
        var topLeft = MapCanvasMath.PixelToScreen(0, 0, dragged, ViewWidth, ViewHeight);
        check(topLeft.X >= -0.001 && topLeft.Y >= -0.001, "夹紧后地图左上角不会跑到视口里");

        var zoomedView = new MapView(2048, 2048, 1.0);
        var zoomCount = MapCanvasMath.VisibleTiles(zoomedView, tiles, MapSize, ViewWidth, ViewHeight, visible);
        check(zoomCount == 4 && visible.All(t => t.Level == 0),
            $"放大到 1:1 时只画视口内的 4 片（{zoomCount} 片，都是 0 级）");
        check(visible[0].Row == 3 && visible[0].Col == 3 && Math.Abs(visible[0].ScreenSize - tiles.Coverage) < 0.001,
            $"瓦片按行优先收集，屏幕边长 = 覆盖 × 缩放（首片 {visible[0].Row},{visible[0].Col}）");
        var origin = MapCanvasMath.PixelToScreen(3 * tiles.Coverage, 3 * tiles.Coverage, zoomedView, ViewWidth, ViewHeight);
        check(Math.Abs(visible[0].ScreenX - origin.X) < 0.001 && Math.Abs(visible[0].ScreenY - origin.Y) < 0.001,
            "瓦片左上角与像素→屏幕换算是同一套");
        check(MapCanvasMath.VisibleTiles(new MapView(-9000, -9000, 1), tiles, MapSize, ViewWidth, ViewHeight, visible) == 0,
            "视口完全在图外时不产生瓦片");

        // 5) 滚轮缩放：鼠标下的地图像素保持不动
        var baseView = new MapView(2048, 2048, 0.5);
        var anchorBefore = MapCanvasMath.ScreenToPixel(620, 180, baseView, ViewWidth, ViewHeight);
        var anchorAfterView = MapCanvasMath.ZoomAt(baseView, 2, 620, 180, ViewWidth, ViewHeight, MapSize);
        var anchorAfter = MapCanvasMath.ScreenToPixel(620, 180, anchorAfterView, ViewWidth, ViewHeight);
        check(Math.Abs(anchorAfterView.Zoom - 1.0) < 1e-9
              && Math.Abs(anchorAfter.X - anchorBefore.X) < 0.5
              && Math.Abs(anchorAfter.Y - anchorBefore.Y) < 0.5,
            $"滚轮放大后鼠标下的像素不动（偏差 {Math.Abs(anchorAfter.X - anchorBefore.X):0.###}）");
        check(Math.Abs(MapCanvasMath.ZoomAt(baseView, 100, 400, 300, ViewWidth, ViewHeight, MapSize).Zoom - MapView.MaxZoom) < 1e-9,
            "缩放上限夹到 4 倍");
        check(Math.Abs(MapCanvasMath.ZoomAt(baseView, 0.001, 400, 300, ViewWidth, ViewHeight, MapSize).Zoom - cover) < 1e-9,
            $"缩放下限停在铺满视口的 {cover:0.####} 倍");

        // 6) 点位命中与画布外跳过
        var probeMarkers = new[]
        {
            new MapDisplayMarker("900001", 1, 11, "星脉一号", 1024, 1024, 12.5, -8.25),
            new MapDisplayMarker("900002", 3, 0, "首领二号", 3072, 3072, 40, 40),
        };
        var hitView = new MapView(1024, 1024, 1);
        check(MapCanvasMath.HitTest(probeMarkers, 404, 302, hitView, ViewWidth, ViewHeight)?.Id == "900001",
            "点击屏幕点命中最近的点位");
        check(MapCanvasMath.HitTest(probeMarkers, 444, 302, hitView, ViewWidth, ViewHeight) is null,
            "离点位太远不算命中");
        check(MapCanvasMath.OnScreen(1024, 1024, hitView, ViewWidth, ViewHeight)
              && !MapCanvasMath.OnScreen(3072, 3072, hitView, ViewWidth, ViewHeight),
            "画布外的点位被跳过");

        // 7) 转换一次：两张图、米制地图包 + 像素展示层 + 素材
        var outA = Path.Combine(root, "out-a");
        var outB = Path.Combine(root, "out-b");
        var a = MapConvert.Run(MapConvertRequest.Create(source, outA, "100,200", copyTiles: true));
        check(a.Maps.Count == 2 && a.Maps.Select(m => m.MapId).SequenceEqual(new[] { "100", "200" }),
            $"两张图都转了（{string.Join(",", a.Maps.Select(m => m.MapId))}）");

        var map100 = a.Maps[0];
        check(map100.Markers == 8 && map100.Points == 8 && map100.Teleports == 2,
            $"100 点位 {map100.Points} / 传送 {map100.Teleports}（只有分类 1 进传送表）");
        check(map100.TileFiles == 4 && map100.TileBytes > 0 && map100.MatchFile == "100.abc123.jpg",
            $"瓦片 {map100.TileFiles} 张 + 整图 {map100.MatchFile}");
        check(File.Exists(map100.DisplayPath) && map100.DisplayBytes > 200,
            $"展示层已写盘（{map100.DisplayBytes} 字节）");

        var map200 = a.Maps[1];
        check(map200.Teleports == 0 && map200.MatchFile is null && map200.TileFiles == 1,
            $"没有传送点、没有整图的图照样能转（{map200.Summary}）");
        check(File.Exists(a.ManifestPath) && MapImporter.Verify(outA).Count == 0,
            "转换产物通过清单自检（哈希对得上）");

        check(a.IconFiles == 1 && File.Exists(Path.Combine(a.IconDir, "i1.png"))
              && a.MissingIcons.SequenceEqual(new[] { "i2" }),
            $"点位图标跟着搬进导入根（{a.IconSummary}）");
        check(a.IconSummary.Contains("缺 1 张", StringComparison.Ordinal)
              && a.IconSummary.Contains("i2", StringComparison.Ordinal),
            "缺图标时说清缺哪张，转换照常完成");

        // 8) 地图包取米制 wx/wz，展示层取像素 x/y，两张表按点位 id 对齐
        var rawPoints = JsonNode.Parse(File.ReadAllText(Path.Combine(outA, "raw", "100", "points.json")))!["points"]!.AsArray();
        var firstPoint = rawPoints[0]!.AsObject();
        check(rawPoints.Count == 8
              && firstPoint["id"]!.GetValue<string>() == "290077"
              && Math.Abs(firstPoint["x"]!.GetValue<double>() - 12.5) < 1e-9
              && Math.Abs(firstPoint["z"]!.GetValue<double>() + 8.25) < 1e-9,
            "地图包点位坐标取米制 wx/wz（不是像素）");
        check(firstPoint["kind"]!.GetValue<string>() == "waypoint"
              && firstPoint["label"]!.GetValue<string>() == "星脉一号",
            "点位类型与名称跟着外部分类走");

        var rawTeleports = JsonNode.Parse(File.ReadAllText(Path.Combine(outA, "raw", "100", "teleports.json")))!["teleports"]!.AsArray();
        check(rawTeleports.Count == 2
              && rawTeleports.All(t => t!["id"]!.GetValue<string>().StartsWith("tp-", StringComparison.Ordinal))
              && rawTeleports[0]!["pointId"]!.GetValue<string>() == "290077",
            $"传送锚点只由分类 1 生成（{rawTeleports.Count} 条，id = tp-点位，pointId 同点位）");
        var rawTeleports200 = JsonNode.Parse(File.ReadAllText(Path.Combine(outA, "raw", "200", "teleports.json")))!["teleports"]!.AsArray();
        check(rawTeleports200.Count == 0, "没有分类 1 的图写出空传送表");

        // 9) 展示层：往返、筛选、计数、与地图包对齐
        var displayPath = Path.Combine(outA, "display", "100.json");
        var displayText = File.ReadAllText(displayPath);
        var layer = MapDisplayLayer.Parse(displayText, "100.json");
        check(layer.MapId == "100" && layer.Name == "新芽山谷" && layer.Size == MapSize && layer.Markers.Count == 8,
            $"展示层记着图名与底图边长（{layer.Name} {layer.Size}）");
        check(layer.ToJsonText() == displayText, "展示层文件往返后逐字相同");

        var marker = layer.FindMarker("290077");
        check(marker is not null
              && Math.Abs(marker.X - 1024.5) < 1e-9 && Math.Abs(marker.Y - 2048.25) < 1e-9
              && Math.Abs(marker.WorldX - 12.5) < 1e-9 && Math.Abs(marker.WorldZ + 8.25) < 1e-9,
            "展示层用像素 x/y，同时保留米制 wx/wz");
        check(layer.CategoryPath(marker!) == "星脉传送点·主城·主城门",
            $"分类层级名落到第三级（{layer.CategoryPath(marker!)}）");
        check(marker!.Item == 111 && layer.CategoryOf(1)!.Subs[0].Items.Count == 1,
            "细项（it）从 categories.json 的 items 读进来并往返保留");
        check(marker!.Icon == "i1", $"展示层保留点位图标名（{marker.Icon}）");

        // 9b) 内置路线：源 routes.json 压平成本地清单，点位 id 转字符串且只留本地存在的
        var routesJson = JsonNode.Parse(File.ReadAllText(Path.Combine(outA, MapRoutes.FileName)))!["routes"]!.AsArray();
        var seg = routesJson[0]!["maps"]!["100"]!["segs"]!.AsArray()[0]!;
        check(a.Routes.Routes == 1 && routesJson[0]!["name"]!.GetValue<string>() == "全图采集"
              && seg["order"]!.AsArray().Select(n => n!.GetValue<string>()).SequenceEqual(new[] { "290077", "290078" })
              && !((JsonObject)seg).ContainsKey("start")
              && seg["name"]!.GetValue<string>() == "路段 1",
            $"内置路线压成段顺序（{a.Routes.Summary}）");
        var routeMap = routesJson[0]!["maps"]!["100"]!;
        check(routeMap["markers"]!.AsArray().Select(n => n!.GetValue<string>()).SequenceEqual(new[] { "290077", "290078" })
              && routeMap["starvein"]!.AsArray()[0]!.GetValue<string>() == "290083",
            "路线点位集合与星脉节点按本地展示层 id 过滤");
        check(!((JsonObject)routesJson[0]!["maps"]!).ContainsKey("200"), "没有路段的图不进路线清单");

        var waypoints = layer.Filter(1, null).ToArray();
        check(waypoints.Length == 2 && waypoints.All(m => m.Id is "290077" or "290083"),
            $"按分类筛点（{waypoints.Length} 条）");
        check(layer.Filter(null, "宝箱").Count() == 2 && layer.Filter(null, "290084").Count() == 1,
            "按名称与点 id 关键词筛点");
        check(layer.CountByCategory()[1] == 2 && layer.CountByCategory()[3] == 1 && layer.CountByCategory().Count == 7,
            "按分类计数用于筛选条上的数字");

        var rawById = rawPoints.ToDictionary(
            p => p!["id"]!.GetValue<string>(),
            p => (X: p!["x"]!.GetValue<double>(), Z: p!["z"]!.GetValue<double>()));
        var drift = layer.Markers
            .Where(m => !rawById.TryGetValue(m.Id, out var world)
                        || Math.Abs(world.X - m.WorldX) > 1e-6
                        || Math.Abs(world.Z - m.WorldZ) > 1e-6)
            .ToArray();
        check(drift.Length == 0, $"展示层与地图包按同一点位 id 对齐（不一致 {drift.Length} 个）");

        // 10) 幂等：同一份输入跑两次，文件集合与每个字节都一致
        MapConvert.Run(MapConvertRequest.Create(source, outB, "100,200", copyTiles: true));
        var filesA = RelativeFiles(outA);
        var filesB = RelativeFiles(outB);
        check(filesA.SequenceEqual(filesB), $"两次转换写出同一批文件（{filesA.Length} 个）");
        var changed = filesA
            .Where(rel => !File.ReadAllBytes(Path.Combine(outA, rel)).SequenceEqual(File.ReadAllBytes(Path.Combine(outB, rel))))
            .ToArray();
        check(changed.Length == 0,
            $"两次转换逐字节一致（差异 {changed.Length} 个{string.Concat(changed.Take(3).Select(c => "：" + c))}）");

        // 11) 只转点名的图 / 不拷素材 / 点名不存在的图要报错
        var onlyOne = MapConvert.Run(MapConvertRequest.Create(source, Path.Combine(root, "out-only"), "200", copyTiles: false));
        check(onlyOne.Maps.Count == 1 && onlyOne.Maps[0].MapId == "200" && onlyOne.Maps[0].TileFiles == 0,
            "只转点名的图，不拷素材时瓦片数为 0");
        check(!Directory.Exists(Path.Combine(root, "out-only", "raw", "100")),
            "没点名的图不产生 raw 目录");

        var unknownCode = string.Empty;
        try
        {
            MapConvert.Run(MapConvertRequest.Create(source, Path.Combine(root, "out-unknown"), "999", copyTiles: false));
        }
        catch (MapSourceException ex)
        {
            unknownCode = ex.Code;
        }

        check(unknownCode == "source-missing", $"点名不存在的图当场报错（{unknownCode}）");

        var missingCode = string.Empty;
        try
        {
            MapConvert.Run(MapConvertRequest.Create(Path.Combine(root, "nope"), Path.Combine(root, "out-nope"), null, copyTiles: false));
        }
        catch (MapSourceException ex)
        {
            missingCode = ex.Code;
        }

        check(missingCode == "source-missing", $"源目录不存在当场报错（{missingCode}）");

        // 12) 站点快照补高度：sid 关联 + 坐标容差，缺 wy 的类不伪造高度
        var snapshot = Path.Combine(source, "site", "snapshot.json");
        var sites = MapSiteSnapshot.Load(snapshot);
        check(sites.Count == 3 && sites.HeightCount == 2,
            $"快照按列还原行数（{sites.Count} 条，其中 {sites.HeightCount} 条带 wy）");
        check(sites.Match("s9", 0, 0, out var noSpot) == SiteMatch.None && noSpot is null,
            "sid 不在快照里 → 高度未知");
        check(sites.Match(null, 0, 0, out _) == SiteMatch.None, "没有 sid 的点位查不到高度");
        check(sites.Match("s7", 9.5, 10.5, out _) == SiteMatch.Coordinate,
            $"sid 命中但坐标差超过 {MapSiteSnapshot.CoordinateTolerance} 米时不采纳");

        var outY = Path.Combine(root, "out-y");
        var withHeights = MapConvert.Run(MapConvertRequest.Create(source, outY, "100", copyTiles: false, snapshot));
        var yPoints = JsonNode.Parse(File.ReadAllText(Path.Combine(outY, "raw", "100", "points.json")))!["points"]!.AsArray();
        var yById = yPoints.ToDictionary(
            p => p!["id"]!.GetValue<string>(),
            p => p!["y"] is { } node ? node.GetValue<double>() : (double?)null);
        check(yById["290077"] is { } hitY && Math.Abs(hitY - 33.25) < 1e-9,
            $"sid 命中就把站点高度补进点位（290077 → y={yById["290077"]}）");
        check(yById["290079"] is null, "快照里那一类没有 wy 列时不写 y（高度未知，不是 0）");
        check(yById["290083"] is null, "坐标对不上的点位放弃高度，不写错的 y");
        check(yById["290078"] is null && yById["290084"] is null, "没有 sid 的点位一律高度未知");
        check(withHeights.Maps[0].HeightPoints == 1 && withHeights.Maps[0].HeightSkipped == 1,
            $"带高度点数 {withHeights.Maps[0].HeightPoints} / 坐标不一致 {withHeights.Maps[0].HeightSkipped}");
        check(withHeights.HeightSummary.StartsWith("带高度 1/8", StringComparison.Ordinal),
            $"汇总给出带高度与总数（{withHeights.HeightSummary}）");
        check(rawPoints.All(p => p!["y"] is null), "不传快照时点位里没有 y，行为与之前完全一致");

        var yTeleports = JsonNode.Parse(File.ReadAllText(Path.Combine(outY, "raw", "100", "teleports.json")))!["teleports"]!.AsArray();
        check(yTeleports.Any(t => t!["id"]!.GetValue<string>() == "tp-290077"
                                  && Math.Abs(t["y"]!.GetValue<double>() - 33.25) < 1e-9),
            "传送锚点带上同一个高度");

        var yLayer = MapDisplayLayer.Parse(File.ReadAllText(Path.Combine(outY, "display", "100.json")), "100.json");
        check(yLayer.FindMarker("290077") is { Wy: { } displayY } && Math.Abs(displayY - 33.25) < 1e-9
              && yLayer.FindMarker("290078")!.Wy is null,
            "展示层记着点位高度，未知的保持空");

        var packagePoints = JsonNode.Parse(File.ReadAllText(Path.Combine(outY, "100.json")))!["points"]!.AsArray();
        var packageY = packagePoints
            .Where(p => p!["id"]!.GetValue<string>() == "290077")
            .Select(p => p!["y"]!.GetValue<double>())
            .ToArray();
        check(packageY.Length == 1 && Math.Abs(packageY[0] - 33.25) < 1e-9,
            "地图包里保留高度（导入器没把 y 吃掉）");

        var outY2 = Path.Combine(root, "out-y2");
        var withHeightsAgain = MapConvert.Run(MapConvertRequest.Create(source, outY2, "100", copyTiles: false, snapshot));
        var yFiles = RelativeFiles(outY);
        check(withHeightsAgain.Maps.Count == 1
              && yFiles.SequenceEqual(RelativeFiles(outY2))
              && yFiles.All(rel => File.ReadAllBytes(Path.Combine(outY, rel))
                  .SequenceEqual(File.ReadAllBytes(Path.Combine(outY2, rel)))),
            $"带快照的转换同样逐字节可重现（{yFiles.Length} 个文件）");

        var siteMissingCode = string.Empty;
        try
        {
            MapConvert.Run(MapConvertRequest.Create(source, Path.Combine(root, "out-site-missing"), null,
                copyTiles: false, Path.Combine(root, "site", "nope.json")));
        }
        catch (MapSourceException ex)
        {
            siteMissingCode = ex.Code;
        }

        check(siteMissingCode == "source-missing", $"快照文件不存在当场报错（{siteMissingCode}）");

        var siteBadCode = string.Empty;
        try
        {
            MapSiteSnapshot.Parse(JsonNode.Parse("""{"spots":{"mark":{"c":[]}}}"""), "bad.json");
        }
        catch (MapSourceException ex)
        {
            siteBadCode = ex.Code;
        }

        check(siteBadCode == "bad-json", $"快照缺 $col 时拒绝解析（{siteBadCode}）");
    }

    private static string[] RelativeFiles(string root) =>
        Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

    /// <summary>造一份最小可用的外部数据：两张图、带子类的分类树、分类 1 与其它分类混排、瓦片与整图。</summary>
    private static void WriteFixture(string source)
    {
        Write(Path.Combine(source, "meta.json"), """
            {
              "100": {
                "name": "新芽山谷",
                "size": 4096,
                "markers": "100.json",
                "display": { "root": "tiles/100/abc123", "hash": "abc123", "tileSize": 512, "levels": 3, "grid": 8 },
                "match": { "file": "match/100.abc123.jpg" }
              },
              "200": {
                "name": "夏露露村",
                "size": 2048,
                "display": { "root": "tiles/200/def456", "hash": "def456", "tileSize": 256, "levels": 3, "grid": 8 }
              }
            }
            """);

        Write(Path.Combine(source, "categories.json"), """
            [
              { "id": 1, "name": "星脉传送点", "icon": "c1", "subcategories": [
                { "id": 11, "name": "主城", "icon": "s11", "items": [ { "id": 111, "name": "主城门", "icon": "i111" } ] },
                { "id": 12, "name": "野外", "icon": "s12" } ] },
              { "id": 3, "name": "首领强敌", "icon": "c3", "subcategories": [] },
              { "id": 16, "name": "宝箱", "icon": "c16" }
            ]
            """);

        Write(Path.Combine(source, "100.json"), """
            [
              { "id": 290077, "t": 1, "sub": 11, "it": 111, "n": "星脉一号", "x": 1024.5, "y": 2048.25, "wx": 12.5, "wz": -8.25, "icon": "i1", "d": "备注一", "sid": "s1" },
              { "id": 290078, "t": 3, "n": "首领二号", "x": 3000, "y": 100, "wx": 100.5, "wz": 200.75, "icon": "i2" },
              { "id": 290079, "t": 4, "n": "宝箱三号", "x": 10, "y": 20, "wx": 1.5, "wz": 2.5, "sid": "s3" },
              { "id": 290080, "t": 16, "n": "宝箱四号", "x": 30, "y": 40, "wx": 3.5, "wz": 4.5 },
              { "id": 290081, "t": 7, "n": "采集五号", "x": 50, "y": 60, "wx": 5.5, "wz": 6.5 },
              { "id": 290082, "t": 10, "n": "采集六号", "x": 70, "y": 80, "wx": 7.5, "wz": 8.5 },
              { "id": 290083, "t": 1, "sub": 11, "n": "星脉七号", "x": 90, "y": 100, "wx": 9.5, "wz": 10.5, "sid": "s7" },
              { "id": 290084, "t": 2, "n": "", "x": 110, "y": 120, "wx": 11.5, "wz": 12.5 }
            ]
            """);

        Write(Path.Combine(source, "routes.json"), """
            [
              { "key": "all/100001", "name": "全图采集", "color": "#7fb8ff", "icon": "tex_c1", "desc": "夹具路线",
                "count": 2, "counts": { "100": 2 },
                "markers": { "100": [ 290077, 290078, 290999 ] },
                "segs": { "100": [
                  { "region": "0", "name": "路段 1", "color": "#7fb8ff", "markerIds": [ 290077 ],
                    "order": [ 290077, 290078 ], "start": 290077, "vias": [], "lines": [], "dashed": false } ] },
                "starvein": { "100": [ { "region": "starvein", "name": "星脉", "color": "#c9a86e", "markerIds": [ 290083 ], "order": [] } ] } }
            ]
            """);

        Write(Path.Combine(source, "200.json"), """
            [
              { "id": "500001", "t": 5, "n": "奇波栖息地", "x": 512, "y": 512, "wx": 10, "wz": 10 },
              { "id": "500002", "t": 14, "n": "探索挑战", "x": 600, "y": 700, "wx": 20, "wz": 30 }
            ]
            """);

        var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0xFF, 0xD9 };
        foreach (var relative in new[]
                 {
                     "tiles/100/abc123/0/0_0.jpg",
                     "tiles/100/abc123/1/1_1.jpg",
                     "tiles/100/abc123/2/3_3.jpg",
                     "tiles/100/abc123/2/4_4.jpg",
                     "tiles/200/def456/0/0_0.jpg",
                 })
        {
            WriteBytes(Path.Combine(source, relative.Replace('/', Path.DirectorySeparatorChar)), jpeg);
        }

        WriteBytes(Path.Combine(source, "match", "100.abc123.jpg"), jpeg);

        // 站点快照（apmap/3 列式）：s1 能对上 290077、s7 坐标故意错位、chest 那一类没有 wy 列。
        Write(Path.Combine(source, "site", "snapshot.json"), """
            {
              "format": "apmap/3",
              "spots": {
                "transfer": {
                  "$col": ["sid", "wx", "wy", "wz"],
                  "c": [["s1", "s7"], [12.5, 999], [33.25, 77.5], [-8.25, 10.5]]
                },
                "chest": {
                  "$col": ["sid", "wx", "wz"],
                  "c": [["s3"], [1.5], [2.5]]
                }
              }
            }
            """);

        // 图标：文件名就是点位里的 icon 名；i1 有图、i2 故意不给，用来验「缺图不中断」。
        WriteBytes(Path.Combine(source, "icons", "i1.png"),
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x01, 0x02 });
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text));
    }

    private static void WriteBytes(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }
}
