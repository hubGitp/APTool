using XingYuan.Core;
using XingYuan.Core.Exploration;

/// <summary>
/// 2-8 扫图覆盖率断言：35m/100m 半径的几何预期、骑行 ⊇ 步行、04:00 切日、撤销（含撤销重置）、持久化往返。
/// 时间一律由断言自己传入，不读系统时钟，所以整组断言可以离线重跑。
/// </summary>
internal static class CoverageAssertions
{
    /// <summary>网格 240×240 格 × 5 米 = 1200×1200 米，原点在 (-600,-600)：100m 半径完全落在图内，不会被裁边影响格数。</summary>
    private const int GridSize = 240;

    private const double Origin = -600;

    public static void Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "xy-coverage-" + Guid.NewGuid().ToString("N"));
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
        Directory.CreateDirectory(root);

        // 1. 默认口径：5 米一格、步行 35m、骑行 100m（2-8 原文数字，改了就是改行为）
        var options = CoverageOptions.Default;
        check(options.CellSize == 5.0 && options.WalkingRadius == 35.0 && options.RidingRadius == 100.0,
            $"默认半径 步行 {options.WalkingRadius:0}m / 骑行 {options.RidingRadius:0}m，{options.CellSize:0}m 一格");

        // 2. 覆盖格数符合几何预期：格数 ≈ πr² / 格面积（面积判据，允许 ±10% 覆盖边缘半格）
        var walking = NewMap("cov-geom");
        var walkingCells = walking.Mark(new Vec2(0, 0), CoverageMode.Walking);
        var expectedWalking = Math.PI * 35 * 35 / (5.0 * 5.0);
        check(Near(walkingCells, expectedWalking, 0.10),
            $"步行 35m 覆盖 {walkingCells} 格，几何预期 {expectedWalking:0.0}（±10%）");

        var riding = NewMap("cov-geom");
        var ridingCells = riding.Mark(new Vec2(0, 0), CoverageMode.Riding);
        var expectedRiding = Math.PI * 100 * 100 / (5.0 * 5.0);
        check(Near(ridingCells, expectedRiding, 0.10),
            $"骑行 100m 覆盖 {ridingCells} 格，几何预期 {expectedRiding:0.0}（±10%）");

        var ratio = (double)ridingCells / Math.Max(1, walkingCells);
        var expectedRatio = (100.0 * 100.0) / (35.0 * 35.0);
        check(Near(ratio, expectedRatio, 0.10), $"骑行/步行 覆盖比 {ratio:0.00}，几何预期 {expectedRatio:0.00}（±10%）");

        // 3. 同一位置骑行覆盖 ⊇ 步行覆盖（半径大的集合必须包含半径小的）
        var walkSet = new HashSet<int>(walking.CoveredIndices);
        var rideSet = new HashSet<int>(riding.CoveredIndices);
        check(walkSet.IsSubsetOf(rideSet), $"骑行覆盖包含全部步行覆盖格（{walkSet.Count} ⊂ {rideSet.Count}）");
        check(rideSet.Count > walkSet.Count, $"骑行覆盖严格多于步行（{rideSet.Count} > {walkSet.Count}）");
        check(Math.Abs(walking.CoveragePercent - (walkingCells * 100.0 / walking.TotalCells)) < 1e-9,
            $"覆盖率百分比 = 已扫格/总格（{walking.CoveragePercent:0.000}%）");
        check(walking.CoveredIndices.All(i => i >= 0 && i < walking.TotalCells) && walking.TotalCells == GridSize * GridSize,
            $"格序号都在网格内（总格 {walking.TotalCells}）");

        // 4. 网格外不点亮也不抛：走错图是调用方该判的事，覆盖率组件不能自己把图扩了
        var outside = NewMap("cov-oob");
        check(outside.Mark(new Vec2(50_000, 50_000)) == 0 && outside.CoveredCells == 0,
            "网格外的位置不点亮任何格（也不抛异常）");
        check(outside.Mark(new Vec2(0, 0)) == walkingCells, "同一位置重复标记的格数可复现（确定性）");
        check(outside.Mark(new Vec2(0, 0)) == 0, "重复标记同一片就不再新增格");

        // 5. 每日重置点固定在本地 04:00：03:59:59 属前一天，04:00:00 属当天
        var justBefore = new DateTimeOffset(2025, 3, 9, 3, 59, 59, TimeSpan.FromHours(8));
        var exactly = new DateTimeOffset(2025, 3, 9, 4, 0, 0, TimeSpan.FromHours(8));
        check(CoverageMap.DayKeyAt(justBefore) != CoverageMap.DayKeyAt(exactly),
            $"03:59:59 与 04:00:00 归属日期不同（{CoverageMap.DayKeyAt(justBefore)} / {CoverageMap.DayKeyAt(exactly)}）");
        check(CoverageMap.DayKeyAt(justBefore) == "2025-03-08" && CoverageMap.DayKeyAt(exactly) == "2025-03-09",
            $"切日点在 04:00 整（{CoverageMap.DayKeyAt(justBefore)} → {CoverageMap.DayKeyAt(exactly)}）");
        check(CoverageMap.DayKeyAt(new DateTimeOffset(2025, 3, 9, 23, 59, 59, TimeSpan.FromHours(8))) == "2025-03-09",
            "23:59:59 仍属当天");

        // 6. ResetIfNewDay：跨日清空、同日不清空，且同一天重复调用幂等
        var day = new DateTimeOffset(2025, 3, 9, 10, 0, 0, TimeSpan.FromHours(8));
        var daily = new CoverageMap("cov-day", GridSize, GridSize, Origin, Origin, null, CoverageMap.DayKeyAt(day));
        daily.Mark(new Vec2(0, 0), CoverageMode.Walking);
        var beforeSameDay = daily.CoveredCells;
        check(!daily.ResetIfNewDay(day.AddHours(2)), "同一天不清空");
        check(daily.CoveredCells == beforeSameDay, $"同日调用后覆盖率没变（{daily.CoveredCells}）");
        check(!daily.ResetIfNewDay(new DateTimeOffset(2025, 3, 10, 2, 0, 0, TimeSpan.FromHours(8))),
            "次日 02:00 仍归前一天（04:00 前不清空）");
        check(daily.CoveredCells == beforeSameDay, "次日 02:00 覆盖率还在");

        check(daily.ResetIfNewDay(day.AddDays(1)), "跨日（>04:00）触发清空");
        check(daily.CoveredCells == 0, $"跨日后覆盖率清零（{daily.CoveredCells}）");
        check(daily.DayKey == CoverageMap.DayKeyAt(day.AddDays(1)), $"归属日期推进到 {daily.DayKey}");
        check(!daily.ResetIfNewDay(day.AddDays(1).AddMinutes(30)), "同一天第二次不清空（幂等）");

        // 7. MarkAt 把切日与标记合成一步：跨日的第一笔标记不会把昨天的覆盖率一起算进来
        var carry = new CoverageMap("cov-carry", GridSize, GridSize, Origin, Origin, null, CoverageMap.DayKeyAt(day));
        carry.Mark(new Vec2(0, 0), CoverageMode.Walking);
        var afterNextDay = carry.MarkAt(new Vec2(0, 0), CoverageMode.Walking, day.AddDays(1));
        check(afterNextDay == walkingCells && carry.CoveredCells == walkingCells,
            $"跨日第一笔标记只剩新的一圈（{carry.CoveredCells}，未翻倍成 {walkingCells * 2}）");

        // 8. 撤销：标记 N 次后 Undo 恢复覆盖率，撤过头只撤掉剩下的
        var undoMap = NewMap("cov-undo");
        var spots = new[] { new Vec2(-100, -100), new Vec2(0, 0), new Vec2(100, 100) };
        var afterFirst = undoMap.Mark(spots[0]);
        var afterSecond = afterFirst + undoMap.Mark(spots[1]);
        var afterThird = afterSecond + undoMap.Mark(spots[2]);
        check(afterThird == walkingCells * 3 && undoMap.CoveredCells == afterThird,
            $"三次互不重叠的标记累计 {afterThird} 格（每次 {walkingCells}）");
        check(undoMap.Undo(2) == 2, "撤销最近 2 次标记");
        check(undoMap.CoveredCells == afterFirst && afterSecond == walkingCells * 2,
            $"撤销 2 次后回到第一次标记后的覆盖率（{undoMap.CoveredCells} vs {afterFirst}；两次时 {afterSecond}）");
        check(undoMap.UndoDepth == 1, $"撤销栈剩 {undoMap.UndoDepth} 条");
        check(undoMap.Undo(5) == 1, "撤销次数超过栈深只撤掉剩下的 1 条");
        check(undoMap.CoveredCells == 0, "全部撤销后覆盖率为 0");
        check(undoMap.Undo(1) == 0, "空栈撤销返回 0");

        // 9. 撤销对「重置」生效：按错一次不能丢一天的扫图记录
        var resetMap = new CoverageMap("cov-reset", GridSize, GridSize, Origin, Origin, null, CoverageMap.DayKeyAt(day));
        var beforeReset = resetMap.Mark(new Vec2(0, 0), CoverageMode.Walking);
        var keyBefore = resetMap.DayKey;
        check(resetMap.ResetIfNewDay(day.AddDays(1)) && resetMap.CoveredCells == 0, "跨日清空生效");
        check(resetMap.LastAction == CoverageActionKind.Reset, "撤销栈顶是「重置」");
        check(resetMap.Undo(1) == 1, "撤销「重置」这一动作本身");
        check(resetMap.CoveredCells == beforeReset, $"撤销重置后恢复清空前的覆盖率（{resetMap.CoveredCells} vs {beforeReset}）");
        check(resetMap.DayKey == keyBefore, $"撤销重置把归属日期一起放回（{resetMap.DayKey}）");

        // 再清空一次：让撤销栈里同时留着「标记」和「重置」两份记录，交给下一节的持久化往返去验
        check(resetMap.ResetIfNewDay(day.AddDays(1)) && resetMap.CoveredCells == 0,
            "再次跨日清空（撤销栈 = 标记 + 重置）");
        check(resetMap.UndoDepth == 2 && resetMap.LastAction == CoverageActionKind.Reset,
            $"撤销栈里同时留着「标记」与「重置」（栈深 {resetMap.UndoDepth}）");

        // 10. 持久化往返：覆盖率与撤销栈都要读回来
        var pathA = Path.Combine(root, "coverage.json");
        var pathB = Path.Combine(root, "coverage-restart.json");
        resetMap.Save(pathA);
        var bytes = File.ReadAllBytes(pathA);
        resetMap.Save(pathA);
        check(File.ReadAllBytes(pathA).SequenceEqual(bytes), $"同一状态两次保存字节一致（{bytes.Length} 字节）");

        var text = File.ReadAllText(pathA);
        check(!text.Contains('\r') && text.Contains('\n'), "换行统一 LF");

        var loaded = CoverageMap.Load(pathA);
        check(loaded.CoveredCells == 0 && loaded.CoveragePercent == 0,
            $"读回后覆盖率与保存时一致（清空状态，{loaded.CoveredCells} 格）");
        check(loaded.CoveredIndices.Count == 0, "读回后没有残留覆盖格");
        check(loaded.DayKey == resetMap.DayKey && loaded.UndoDepth == resetMap.UndoDepth
              && loaded.LastAction == resetMap.LastAction,
            $"读回后归属日期与撤销栈都在（{loaded.DayKey} / 栈深 {loaded.UndoDepth} / 栈顶 {loaded.LastAction}）");
        check(loaded.Width == resetMap.Width && loaded.Height == resetMap.Height
              && loaded.OriginX == resetMap.OriginX && loaded.CellSize == resetMap.CellSize,
            "读回后网格几何一致");

        loaded.Save(pathB);
        check(File.ReadAllBytes(pathB).SequenceEqual(bytes), "重启后（Load 再 Save）字节仍一致");

        check(loaded.Undo(1) == 1 && loaded.CoveredCells == beforeReset,
            $"读回后撤销「重置」仍然生效（0 → {loaded.CoveredCells}，清空前 {beforeReset}）");
        check(loaded.CoveredIndices.SequenceEqual(walking.CoveredIndices),
            "撤销重置恢复的格与当初标记的格完全一致");
        check(loaded.Undo(1) == 1 && loaded.CoveredCells == 0, "再撤销一次（撤销那笔标记）后覆盖率为 0");
        check(loaded.UndoDepth == 0 && loaded.Undo(1) == 0, "栈空后再撤销返回 0");

        // 11. 坏文件：明确报 coverage-bad:<detail>，不返回半份覆盖率
        var brokenPath = Path.Combine(root, "broken.json");
        File.WriteAllText(brokenPath, "{ broken");
        check(Throws<InvalidDataException>(() => CoverageMap.Load(brokenPath), "coverage-bad:bad-json"),
            "坏文件的错误码是 coverage-bad:bad-json");
        check(Throws<InvalidDataException>(() => CoverageMap.Load(Path.Combine(root, "nope.json")), "coverage-bad:missing"),
            "文件不存在报 coverage-bad:missing");
        var tampered = File.ReadAllText(pathA).Replace("\"schema\": 1", "\"schema\": 9", StringComparison.Ordinal);
        check(!string.Equals(tampered, File.ReadAllText(pathA), StringComparison.Ordinal), "篡改样本确实改到了字节");
        File.WriteAllText(brokenPath, tampered);
        check(Throws<InvalidDataException>(() => CoverageMap.Load(brokenPath), "coverage-bad:schema-unsupported"),
            "schema 不认识时明确拒绝，而不是按当前版本硬解");
    }

    private static CoverageMap NewMap(string mapId) =>
        new(mapId, GridSize, GridSize, Origin, Origin);

    /// <summary>相对误差判据：|实际/期望 - 1| ≤ tolerance。</summary>
    private static bool Near(double actual, double expected, double tolerance) =>
        expected > 0 && Math.Abs((actual / expected) - 1.0) <= tolerance;

    private static bool Throws<T>(Action action, string expectedCode) where T : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (T ex)
        {
            return ex.Message.StartsWith(expectedCode, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }
}
