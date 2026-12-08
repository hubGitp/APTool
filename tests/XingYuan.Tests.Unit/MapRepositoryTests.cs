using System.Text;
using XingYuan.Core.Maps;
using Xunit;

namespace XingYuan.Tests.Unit;

public class MapRepositoryTests
{
    [Fact] public void ProjectionNormalizesAndClampsMapCoordinates()
    {
        Assert.True(MapProjection.TryNormalize(2048, 1024, 4096, out double nx, out double ny));
        Assert.Equal(0.5, nx, 6);
        Assert.Equal(0.25, ny, 6);

        // 越界坐标夹到边界，不外溢到画布外
        Assert.True(MapProjection.TryNormalize(-100, 5000, 4096, out nx, out ny));
        Assert.Equal(0, nx, 6);
        Assert.Equal(1, ny, 6);

        Assert.True(MapProjection.IsInside(0, 0, 4096));
        Assert.True(MapProjection.IsInside(4096, 4096, 4096));
        Assert.False(MapProjection.IsInside(4097, 10, 4096));
        Assert.False(MapProjection.IsInside(double.NaN, 10, 4096));
    }

    [Fact] public void ProjectionRejectsInvalidInput()
    {
        Assert.False(MapProjection.TryNormalize(1, 1, 0, out _, out _));
        Assert.False(MapProjection.TryNormalize(double.NaN, 1, 4096, out _, out _));
        Assert.False(MapProjection.TryNormalize(1, double.PositiveInfinity, 4096, out _, out _));
    }

    [Fact] public void MapKeyNormalizationOnlyAcceptsDigits()
    {
        Assert.True(MapProjection.TryNormalizeMapKey("100", out string key));
        Assert.Equal("100", key);
        Assert.True(MapProjection.TryNormalizeMapKey("100.0", out key));
        Assert.Equal("100", key);

        Assert.False(MapProjection.TryNormalizeMapKey("", out _));
        Assert.False(MapProjection.TryNormalizeMapKey(null, out _));
        Assert.False(MapProjection.TryNormalizeMapKey("../etc", out _));
        Assert.False(MapProjection.TryNormalizeMapKey("10a", out _));
        Assert.False(MapProjection.TryNormalizeMapKey("123456789", out _));
    }

    [Fact] public void RepositoryReadsMetaMarkersAndRoutes()
    {
        string meta = """
        {
          "100": { "name": "测试地图", "size": 4096, "file": "match/100.abc.jpg", "markers": "100.json",
                   "match": { "file": "match/100.abc.jpg", "size": 4096, "hash": "abc" } },
          "200": { "name": "小图", "size": 2048, "file": "200.jpg", "markers": "200.json" }
        }
        """;
        string markers = """
        [
          { "id": 1, "t": 2, "sub": 3, "it": 0, "x": 100.5, "y": 200.5, "n": "点位A", "icon": "i", "d": "", "sid": "s.1", "wx": 1.5, "wz": -2.5 },
          { "id": 2, "t": 2, "sub": 0, "it": 1, "x": 4096, "y": 0, "n": "点位B", "icon": "i", "d": "desc", "sid": "s.2" }
        ]
        """;
        string routes = """
        [
          { "key": "all/1", "name": "路线1", "color": "#7fb8ff", "icon": "ic", "desc": "d", "count": 2,
            "counts": { "100": 2 },
            "markers": { "100": [1, 2] },
            "segs": { "100": [ { "region": "0", "name": "段1", "color": "#7fb8ff", "markerIds": [1, 2], "order": [1, 2],
                                 "start": 1, "vias": [null, 2],
                                 "lines": [ [ [100.5, 200.5, 1], [4096, 0, -2] ] ], "dashed": true } ] } }
        ]
        """;

        string root = CreateMapsDir(meta, ("match/100.abc.jpg", "x"), ("100.json", markers), ("routes.json", routes));
        try
        {
            var repo = new MapRepository(root);
            Assert.True(repo.IsAvailable);
            Assert.Null(repo.LoadError);

            Assert.Equal(2, repo.Maps.Count);
            Assert.Equal("100", repo.Maps[0].Key);          // 按 key 数字升序
            Assert.Equal("200", repo.Maps[1].Key);
            Assert.Equal("测试地图", repo.Maps[0].Name);
            Assert.Equal(4096, repo.Maps[0].Size);
            Assert.Equal("abc", repo.Maps[0].ImageHash);
            Assert.True(repo.Maps[0].HasImage);

            var list = repo.GetMarkers("100");
            Assert.Equal(2, list.Count);
            Assert.Equal("点位A", list[0].N);
            Assert.Equal(2, list[0].T);
            Assert.Equal(1.5, list[0].Wx);
            Assert.True(repo.TryGetMarker("100", 2, out var marker));
            Assert.Equal("点位B", marker.N);
            Assert.False(repo.TryGetMarker("100", 99, out _));
            Assert.False(repo.TryGetMarker("../evil", 1, out _));

            var route = Assert.Single(repo.Routes);
            Assert.Equal(2, route.CountOn("100"));
            Assert.Equal(0, route.CountOn("200"));
            var seg = Assert.Single(route.SegsOn("100"));
            Assert.Equal(1, seg.Start);
            Assert.True(seg.Dashed);
            Assert.Null(seg.Vias[0]);
            Assert.Equal(2, seg.Vias[1]);
            var line = Assert.Single(seg.Lines);
            Assert.Equal(2, line.Length);
            Assert.Equal(1, line[0].MarkerId);
            Assert.Equal(-2, line[1].MarkerId);   // 负 id 原样保留
            Assert.True(MapProjection.TryNormalize(line[1].X, line[1].Y, 4096, out double nx, out double ny));
            Assert.Equal(1, nx, 6);
            Assert.Equal(0, ny, 6);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact] public void RepositoryRejectsMapKeysOutsideWhitelist()
    {
        string meta = """
        {
          "../evil": { "name": "x", "size": 4096, "file": "a.jpg", "markers": "a.json" },
          "abc":     { "name": "y", "size": 4096, "file": "a.jpg", "markers": "a.json" },
          "100":     { "name": "ok", "size": 4096, "file": "a.jpg", "markers": "a.json" }
        }
        """;
        string root = CreateMapsDir(meta);
        try
        {
            var repo = new MapRepository(root);
            var map = Assert.Single(repo.Maps);
            Assert.Equal("100", map.Key);
            Assert.False(MapRepository.IsValidMapKey("../evil"));
            Assert.False(MapRepository.IsValidMapKey("abc"));
            Assert.True(MapRepository.IsValidMapKey("100"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact] public void RepositoryRejectsPathsOutsideMapsDirectory()
    {
        string meta = """
        {
          "100": { "name": "越界", "size": 4096, "file": "../outside.jpg", "markers": "100.json" },
          "101": { "name": "绝对", "size": 4096, "file": "C:/Windows/win.ini", "markers": "101.json" },
          "102": { "name": "扩展名", "size": 4096, "file": "map.exe", "markers": "102.json" },
          "103": { "name": "点位越界", "size": 4096, "file": "103.jpg", "markers": "../103.json" },
          "104": { "name": "正常", "size": 4096, "file": "match/104.jpg", "markers": "104.json" }
        }
        """;
        string root = CreateMapsDir(meta);
        try
        {
            var repo = new MapRepository(root);
            var map = Assert.Single(repo.Maps);
            Assert.Equal("104", map.Key);
            Assert.StartsWith(Path.GetFullPath(root), map.ImagePath, StringComparison.OrdinalIgnoreCase);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact] public void RepositoryReportsMissingAssetDirectory()
    {
        var repo = new MapRepository(Path.Combine(AppContext.BaseDirectory, "no-such-maps-" + Guid.NewGuid().ToString("N")));
        Assert.False(repo.IsAvailable);
        Assert.NotNull(repo.LoadError);
        Assert.Empty(repo.Maps);
        Assert.Empty(repo.GetMarkers("100"));
        Assert.Empty(repo.Routes);
    }

    [Fact] public void RepositoryReadsRepositoryMapAssets()
    {
        var repo = new MapRepository();
        Assert.True(repo.IsAvailable, "仓库 assets\\maps 应能从测试输出目录向上找到");

        Assert.Equal(4, repo.Maps.Count);
        Assert.All(repo.Maps, m => Assert.True(m.HasImage, $"缺少底图 {m.Key}"));
        Assert.All(repo.Maps, m => Assert.True(m.HasMarkers, $"缺少点位 {m.Key}"));
        Assert.All(repo.Maps, m => Assert.True(MapRepository.IsValidMapKey(m.Key)));

        Assert.NotEmpty(repo.GetMarkers("100"));
        Assert.NotEmpty(repo.Routes);
        Assert.NotEmpty(repo.Categories);

        // 真实路线折线必须都能归一化到 0–1，否则地图页会画到画布外
        foreach (var route in repo.Routes)
            foreach (var key in new[] { "100", "101", "200" })
            {
                int size = repo.FindMap(key)!.Size;
                foreach (var seg in route.SegsOn(key))
                    foreach (var line in seg.Lines)
                        foreach (var p in line)
                            Assert.True(MapProjection.TryNormalize(p.X, p.Y, size, out double nx, out double ny));
            }
    }

    private static string CreateMapsDir(string metaJson, params (string Relative, string Content)[] files)
    {
        string root = Path.Combine(AppContext.BaseDirectory, "maps-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "meta.json"), metaJson, new UTF8Encoding(false));
        foreach (var (relative, content) in files)
        {
            string full = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content, new UTF8Encoding(false));
        }
        return root;
    }
}
