using XingYuan.Core.Maps;

/// <summary>
/// 竖向分层（E 批）的纯逻辑断言：上下三态、容差边界、同址多层簇的半径与高差阈值，
/// 以及邻居排序的确定性。全部离线，不需要地图包或游戏窗口。
/// </summary>
internal static class MapVerticalAssertions
{
    public static void Run(Action<bool, string> check)
    {
        // 1) 三态：任一高度未知就只能是「高度未知」，不能被当成同一层
        var unknown = MapVertical.Judge(null, 40);
        check(unknown.Side == VerticalSide.Unknown && unknown.Delta is null, "点位没高度 → 高度未知");
        check(MapVertical.Judge(40, null).Side == VerticalSide.Unknown, "参照高度未知 → 高度未知");
        check(MapVertical.Judge(null, null).IsStacked == false, "两边都未知时不算分层");
        check(MapVertical.Judge(double.NaN, 40).Side == VerticalSide.Unknown, "NaN 高度按未知处理");
        check(MapVertical.Judge(40, double.PositiveInfinity).Side == VerticalSide.Unknown, "无穷高度按未知处理");

        // 2) 容差边界：默认 2 米以内算同一层，超过就明确说头上 / 脚下
        check(MapVertical.Judge(42, 40) is { Side: VerticalSide.Same, Delta: 2 },
            "高差正好 2 米 → 同一层（边界含等号）");
        check(MapVertical.Judge(42.5, 40).Side == VerticalSide.Above, "高差 2.5 米 → 在头上");
        check(MapVertical.Judge(37, 40) is { Side: VerticalSide.Below, Delta: -3 }, "高差 -3 米 → 在脚下");
        check(MapVertical.Judge(44.5, 40, sameLevelMeters: 5).Side == VerticalSide.Same,
            "放宽容差到 5 米后 4.5 米算同一层（容差可调）");
        check(MapVertical.Judge(46, 40) is { IsStacked: true, Delta: 6 }, "6 米高差算分层，需要提示找入口");
        check(MapVertical.Judge(40.0001, 40) is { Delta: 0, Side: VerticalSide.Same },
            "高差比点位精度还小时抹平为 0（仍算同一层）");

        // 3) 同址多层：水平 10 米内、高差 6 米以上才认，其余都是坡道
        var stacked = MapVertical.Stack([
            new MapPoint("a", MapPointKind.Chest, 100, 100, Y: 30),
            new MapPoint("b", MapPointKind.Chest, 103, 104, Y: 42),
            new MapPoint("c", MapPointKind.Poi, 130, 100, Y: 90), // 水平 30 米，不算同址
            new MapPoint("d", MapPointKind.Poi, 200, 200, Y: 35), // 另一个位置
            new MapPoint("e", MapPointKind.Poi, 200, 200), // 没高度，不参与
            new MapPoint("f", MapPointKind.Poi, 201, 200, Y: 40), // 高差 5 米，只算坡道
        ]);
        check(stacked.StackedPoints == 2, $"同址多层只收带高度且够高差的点位（{stacked.StackedPoints} 个）");
        check(stacked.Contains("a") && stacked.Contains("b") && !stacked.Contains("c"),
            "水平超半径的不进簇");
        check(!stacked.Contains("d") && !stacked.Contains("f"), "高差不足 6 米不认作上下层（坡道）");
        check(!stacked.Contains("e"), "没有高度的点位不参与同址判定");
        check(stacked.NeighborsOf("a") is [{ Id: "b", DeltaY: 12 }], "a 的邻居只有 b，且记的是「在它上方 12 米」");
        check(stacked.NeighborsOf("b") is [{ Id: "a", DeltaY: -12 }], "b 看到的是「在它下方 12 米」");
        check(stacked.NeighborsOf("c").Count == 0 && stacked.NeighborsOf("没有这号").Count == 0,
            "查不到的点位返回空表，不抛");

        // 4) 上下最近层：找「走两步就到」的那一层
        var layers = MapVertical.Stack([
            new MapPoint("low", MapPointKind.Chest, 0, 0, Y: 0),
            new MapPoint("mid", MapPointKind.Chest, 1, 1, Y: 9),
            new MapPoint("top", MapPointKind.Chest, 2, 2, Y: 30),
        ]);
        check(layers.NearestAbove("low") is { Id: "mid", DeltaY: 9 }, "上方最近的是 mid（9 米），不是最高的 top");
        check(layers.NearestBelow("top") is { Id: "mid", DeltaY: -21 }, "下方最近的是 mid");
        check(layers.NearestAbove("top") is null, "最高层没有上方邻居");
        check(layers.NearestBelow("low") is null, "最低层没有下方邻居");

        // 5) 确定性：同一批数据跑两次，邻居顺序必须一模一样（界面提示依赖它）
        var again = MapVertical.Stack([
            new MapPoint("low", MapPointKind.Chest, 0, 0, Y: 0),
            new MapPoint("mid", MapPointKind.Chest, 1, 1, Y: 9),
            new MapPoint("top", MapPointKind.Chest, 2, 2, Y: 30),
        ]);
        check(string.Join(",", layers.NeighborsOf("low").Select(n => n.ToString()))
              == string.Join(",", again.NeighborsOf("low").Select(n => n.ToString())),
            "两次建索引的邻居顺序一致（高差大的在前）");
        check(layers.NeighborsOf("low").Count == 2, "同址三个点位时 low 有两个上方邻居");
        check(MapVertical.Stack([]).StackedPoints == 0 && MapVertical.Stack([new MapPoint("solo", MapPointKind.Poi, 0, 0, Y: 5)]).StackedPoints == 0,
            "空表与单点都得到空索引");
        check(MapStackIndex.Empty.Contains("a") == false && MapStackIndex.Empty.NeighborsOf("a").Count == 0,
            "空索引查任何点位都是空");

        // 跨网格线：坐标落在 10 米格子的两侧，仍必须认出是上下层（格边长等于判定半径，靠 3×3 邻格兜住）。
        var across = MapVertical.Stack([
            new MapPoint("left", MapPointKind.Chest, 9.9, 0, Y: 10),
            new MapPoint("right", MapPointKind.Chest, 10.1, 0, Y: 30),
        ]);
        check(across.Contains("left") && across.Contains("right"), "高差 20 米的一对即使跨 10 米格子边界也算叠置");

        // NaN / 无穷高度不许污染索引：自己不能成层，也不能把同址的正常点位拖成叠置。
        var dirty = MapVertical.Stack([
            new MapPoint("good", MapPointKind.Chest, 300, 300, Y: 10),
            new MapPoint("nan", MapPointKind.Chest, 300, 300, Y: double.NaN),
            new MapPoint("inf", MapPointKind.Chest, 300, 300, Y: double.PositiveInfinity),
        ]);
        check(dirty.StackedPoints == 0 && dirty.NeighborsOf("good").Count == 0,
            "NaN / 无穷高度当作没有高度，不参与同址判定");
    }
}
