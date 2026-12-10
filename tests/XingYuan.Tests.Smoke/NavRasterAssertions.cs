using System.Diagnostics;
using XingYuan.Core;
using XingYuan.Core.Maps;
using XingYuan.Core.Navigation;

/// <summary>
/// 2-2 导航网格光栅化断言：面片 → 1 米格网、标签合并、连通域、剪枝、二进制往返、耗时预算。
/// </summary>
internal static class NavRasterAssertions
{
    public static void Run(Action<bool, string> check)
    {
        var package = BuildPackage();
        var baked = NavMeshRasterizer.Bake(package);

        // 1. 覆盖面积：40×40 的面片去掉 10×10 的障碍，可走格应该在一千五上下
        var expected = (40 * 40) - (10 * 10);
        check(baked.Width >= 41 && baked.Height >= 41, $"格网尺寸 {baked.Width}×{baked.Height}");
        check(Math.Abs(baked.Stats.WalkableCells - expected) <= 120,
            $"可走格 {baked.Stats.WalkableCells}，期望 ≈{expected}（±120，边缘半格）");
        check(baked.Stats.TotalCells == baked.Width * baked.Height, "格数统计与格网一致");

        // 2. 标签：障碍挡住行走，路面保留可行走并且带 Road 标记
        check(!baked.Grid.IsWalkable(baked.Grid.ToCell(new Vec2(15, 15)).X, baked.Grid.ToCell(new Vec2(15, 15)).Z),
            "障碍区内不可走");
        var roadCell = baked.Grid.ToCell(new Vec2(20, 27.5));
        check(baked.TagAt(roadCell.X, roadCell.Z).HasFlag(NavCellTag.Road), $"道路格带 Road 标记（{baked.TagAt(roadCell.X, roadCell.Z)}）");
        check(baked.Grid.IsWalkable(roadCell.X, roadCell.Z), "道路格可走");

        // 3. 绕障碍寻路：路径必须存在，且不穿过障碍矩形
        var path = baked.Grid.FindPath(new Vec2(2, 2), new Vec2(38, 38));
        check(path.Count > 2, $"绕障碍路径点数 {path.Count}");
        check(path.All(p => !(p.X > 10.5 && p.X < 19.5 && p.Y > 10.5 && p.Y < 19.5)), "路径不穿障碍");

        // 4. 剪枝：远离主区域的孤岛（1 格）必须被剪掉，且影响统计
        var stray = baked.Grid.ToCell(new Vec2(100.5, 100.5));
        check(!baked.Grid.IsWalkable(stray.X, stray.Z), "孤岛被剪枝");
        check(baked.Stats.PrunedCells >= 1, $"剪掉 {baked.Stats.PrunedCells} 格孤岛");
        check(baked.Stats.Components >= 1 && baked.Stats.LargestComponentCells >= expected - 200,
            $"连通域 {baked.Stats.Components} 个，最大 {baked.Stats.LargestComponentCells} 格");

        // 5. 二进制往返：解回来标签、尺寸、原点都一致，再序列化字节相同
        var bytes = baked.ToBytes();
        var restored = BakedNavGrid.FromBytes(bytes);
        check(restored.Width == baked.Width && restored.Height == baked.Height, "往返尺寸一致");
        check(restored.OriginX == baked.OriginX && restored.OriginZ == baked.OriginZ, "往返原点一致");
        check(restored.Tags.SequenceEqual(baked.Tags), "往返标签数组一致");
        check(restored.ToBytes().SequenceEqual(bytes), $"往返后字节一致（{bytes.Length} 字节）");

        // 6. 确定性：同一输入两次烘焙必须字节一致
        check(NavMeshRasterizer.Bake(package).ToBytes().SequenceEqual(bytes), "两次烘焙字节一致");

        // 7. 分辨率：半米格网格数约为 1 米格网的四倍
        var fine = NavMeshRasterizer.Bake(package, new NavBakeOptions { CellSize = 0.5 });
        check(fine.Width >= (baked.Width * 2) - 4 && fine.Height >= (baked.Height * 2) - 4,
            $"半米格网 {fine.Width}×{fine.Height}");
        check(fine.Stats.WalkableCells > baked.Stats.WalkableCells * 3, $"半米可走格 {fine.Stats.WalkableCells} > 1 米 {baked.Stats.WalkableCells} 的 3 倍");

        // 8. 耗时预算：512×512 的场景烘焙必须远低于 30s 上限，32 格寻路必须低于 10ms
        var big = BuildPackage(512);
        var watch = Stopwatch.StartNew();
        var bigGrid = NavMeshRasterizer.Bake(big);
        watch.Stop();
        check(watch.Elapsed.TotalSeconds < 30, $"512×512 烘焙 {watch.Elapsed.TotalMilliseconds:0}ms（预算 30s）");
        check(bigGrid.Stats.WalkableCells > 200_000, $"512×512 可走格 {bigGrid.Stats.WalkableCells}");

        var search = Stopwatch.StartNew();
        var longPath = bigGrid.Grid.FindPath(new Vec2(2, 2), new Vec2(500, 500));
        search.Stop();
        // 512×512 对角是 724 米、26 万格的极端查询，路由执行器只做局部重规划，用 60ms 兜底；
        // 真实规模的 100 米级查询必须留在单帧预算内（10ms）。
        check(longPath.Count > 2 && search.Elapsed.TotalMilliseconds < 60,
            $"512 格对角寻路 {search.Elapsed.TotalMilliseconds:0.00}ms / {longPath.Count} 点（预算 60ms）");

        var local = Stopwatch.StartNew();
        var localPath = bigGrid.Grid.FindPath(new Vec2(200, 200), new Vec2(260, 260));
        local.Stop();
        check(localPath.Count > 2 && local.Elapsed.TotalMilliseconds < 10,
            $"60 米级寻路 {local.Elapsed.TotalMilliseconds:0.00}ms / {localPath.Count} 点（预算 10ms）");
    }

    private static MapPackage BuildPackage(int size = 40) => new(
        "nav-test",
        "导航测试图",
        "self-survey",
        [],
        [],
        [
            new MapRegion("r-obstacle", MapRegionTag.Obstacle, Rect(10, 10, 20, 20)),
            new MapRegion("r-road", MapRegionTag.Road, Rect(0, 25, size, 30)),
        ],
        [
            new MapNavPolygon("n-field", MapRegionTag.Walkable, Rect(0, 0, size, size)),
            // 远方的 1 格孤岛：验证剪枝
            new MapNavPolygon("n-island", MapRegionTag.Walkable, Rect(100, 100, 101, 101)),
        ],
        []);

    private static List<Vec2> Rect(double minX, double minZ, double maxX, double maxZ) =>
        [new Vec2(minX, minZ), new Vec2(maxX, minZ), new Vec2(maxX, maxZ), new Vec2(minX, maxZ)];
}