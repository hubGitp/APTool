using XingYuan.Core;
using XingYuan.Core.Navigation;
using XingYuan.Core.Recording;

/// <summary>
/// 2-4 分段录制断言：单段重录、拼线交给执行器跑通、缺段报错、台账持久化、循环队列。
/// 拼出来的路线会真的进 <see cref="RouteExecutor"/>，用 6 米/秒的运动学替身走一遍，
/// 断言的是「能不能走到」，不是「函数返回了某个值」。
/// </summary>
internal static class SegmentAssertions
{
    public static void Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "xy-segment-" + Guid.NewGuid().ToString("N"));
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
        var grid = RectGrid(200);
        var book = new SegmentBook();

        // 1. 单段重录：同 RouteId + SegmentIndex 覆盖，段数不变、Version 自增、ReplacedCount 记账、内容是新版本
        var first = book.Upsert(new RecordedSegment("rec-a1", "r-demo", 0,
            Seg("seg-a", P("p1", 20, 0), P("p2", 20, 60)), "2025-03-08T21:00:00Z", "首录"));
        check(book.Count == 1 && first.Version == 1 && first.ReplacedCount == 0,
            $"首录版本 1 / 覆盖 0（{first.Version}/{first.ReplacedCount}）");

        var second = book.Upsert(new RecordedSegment("rec-a2", "r-demo", 0,
            Seg("seg-a", P("p1", 20.0004, 4), P("p2", 20, 56)), "2025-03-09T01:00:00Z", "重录：起点往后挪 4 米"));
        check(book.Count == 1, $"单段重录后段数不变（{book.Count}）");
        check(second.Version == first.Version + 1, $"重录后 Version 自增（{second.Version}）");
        check(second.ReplacedCount == first.ReplacedCount + 1, $"重录后 ReplacedCount 增加（{second.ReplacedCount}）");
        var latest = book.Get("r-demo", 0)!;
        check(latest.Id == "rec-a2" && latest.RecordedAtUtc == "2025-03-09T01:00:00Z" && latest.Note == "重录：起点往后挪 4 米",
            "台账里留下的是新版本（id/时间/备注都是新的）");
        check(latest.Segment.Points.Count == 2 && latest.Segment.Points[0].Z == 4 && latest.Segment.Points[1].Z == 56,
            $"Segment 内容是重录后的坐标（起点 z={latest.Segment.Points[0].Z}、终点 z={latest.Segment.Points[1].Z}）");
        check(latest.Segment.Points[0].X == 20, $"录入即规整到三位小数（20.0004 → {latest.Segment.Points[0].X}）");

        // 2. 组线：两段拼成 RouteDefinition，交给执行器走通（三段点位的简单路线）
        book.Upsert(new RecordedSegment("rec-b0", "r-walk", 0,
            Seg("seg-0", P("p1", 20, 0), P("p2", 20, 60)), "2025-03-09T02:00:00Z", null));
        book.Upsert(new RecordedSegment("rec-b1", "r-walk", 1,
            Seg("seg-1", P("p3", 20, 60), P("p4", 20, 120)), "2025-03-09T02:10:00Z", "第二段"));
        var route = book.ToRoute("r-walk", "演示路线", "nav-test", 1);
        check(route.Segments.Count == 2 && route.Segments[0].Id == "seg-0" && route.Segments[1].Id == "seg-1",
            $"两段拼成一条路线（{string.Join(",", route.Segments.Select(s => s.Id))}）");
        check(route.Id == "r-walk" && route.MapId == "nav-test" && route.LoopCount == 1, "路线 id / 图 id / 圈数来自调用方");

        var run = Simulate(new RouteExecutor(route, grid), new Vec2(20, 0));
        check(run.Decisions[^1].Status == RouteRunStatus.Arrived,
            $"拼出来的路线能走完（{run.Decisions.Count} 帧 / {run.Elapsed:0.0}s，{run.Decisions[^1].Reason}）");
        check(Vec2.Distance(run.Position, new Vec2(20, 120)) <= 2.6,
            $"终点误差 {Vec2.Distance(run.Position, new Vec2(20, 120)):0.00}m（到达半径 2.5）");
        check(string.Join(",", run.Decisions.Select(d => d.SegmentId).Distinct()) == "seg-0,seg-1",
            $"决策里路过两段（{string.Join(",", run.Decisions.Select(d => d.SegmentId).Distinct())}）");

        var looping = book.ToRoute("r-walk", "演示路线", "nav-test", 2);
        var loopRun = Simulate(new RouteExecutor(looping, grid), new Vec2(20, 0));
        check(loopRun.Decisions[^1].Status == RouteRunStatus.Arrived && loopRun.Decisions[^1].LoopIndex == 2,
            $"圈数 2 的同一条路线跑两遍才收工（LoopIndex {loopRun.Decisions[^1].LoopIndex}）");

        // 3. 缺段必须报错：段序号不连续时绝不许产出一条"悄悄少一段"的路线
        var gap = new SegmentBook();
        gap.Upsert(new RecordedSegment("rec-g0", "r-gap", 0,
            Seg("seg-g0", P("a", 0, 0), P("b", 10, 0)), "2025-03-09T03:00:00Z", null));
        gap.Upsert(new RecordedSegment("rec-g2", "r-gap", 2,
            Seg("seg-g2", P("c", 20, 0), P("d", 30, 0)), "2025-03-09T03:10:00Z", null));
        check(Throws<SegmentBookException>(() => gap.ToRoute("r-gap", "缺段路线", "nav-test", 1), "segment-missing:1"),
            "缺第 1 段时组线报 segment-missing:1");
        check(Throws<SegmentBookException>(() => new SegmentBook().ToRoute("r-empty", "空路线", "nav-test", 1), "segment-missing:0"),
            "一段都没录时组线报 segment-missing:0");

        // 4. 循环队列：按顺序取段，走到末尾回卷到 0
        var order = book.Order("r-walk");
        check(string.Join(",", order) == "seg-0,seg-1", $"段顺序按段序号升序（{string.Join(",", order)}）");
        var taken = new List<string>();
        var index = -1;
        for (var i = 0; i < 5; i++)
        {
            (index, var value) = SegmentBook.NextCyclic(order, index);
            taken.Add(value);
        }

        check(string.Join(",", taken) == "seg-0,seg-1,seg-0,seg-1,seg-0",
            $"循环队列取 5 次（{string.Join(",", taken)}）");
        check(Throws<SegmentBookException>(() => SegmentBook.NextCyclic(Array.Empty<string>(), -1), "segment-order-empty"),
            "空队列取下一段必须报 segment-order-empty");

        // 5. 空字符串字段也要存得下、读得回：录入侧把 null 规整成 ""，
        //    读回来时若把 "" 当"缺字段"，就会出现"存盘成功、重启报坏文件"。
        book.Upsert(new RecordedSegment(string.Empty, "r-bare", 0,
            Seg(string.Empty, P(string.Empty, 1, 2)), string.Empty, null));

        // 6. 持久化：Save → Load → 字段全等；重启后再 Save 字节一致
        var bookPath = Path.Combine(root, "segments.json");
        var bookPath2 = Path.Combine(root, "segments-restart.json");
        book.Save(bookPath);
        var bytes = File.ReadAllBytes(bookPath);
        book.Save(bookPath);
        check(File.ReadAllBytes(bookPath).SequenceEqual(bytes), $"同一台账两次保存字节一致（{bytes.Length} 字节）");

        var text = File.ReadAllText(bookPath);
        check(!text.Contains('\r') && text.Contains('\n'), "换行统一 LF");
        check(text.Contains("第二段", StringComparison.Ordinal), "中文备注原样落盘（没被转义成 \\uXXXX）");
        check(!bytes.Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }), "台账不带 BOM");

        var loaded = SegmentBook.Load(bookPath);
        var sameFields = loaded.Count == book.Count;
        foreach (var routeId in new[] { "r-demo", "r-walk", "r-gap", "r-bare" })
        {
            var expected = book.List(routeId);
            var actual = loaded.List(routeId);
            sameFields &= expected.Count == actual.Count;
            for (var i = 0; i < Math.Min(expected.Count, actual.Count); i++)
            {
                var a = expected[i];
                var b = actual[i];
                sameFields &= a.Id == b.Id && a.RouteId == b.RouteId && a.SegmentIndex == b.SegmentIndex
                              && a.Version == b.Version && a.ReplacedCount == b.ReplacedCount
                              && a.RecordedAtUtc == b.RecordedAtUtc && a.Note == b.Note
                              && a.Segment.Id == b.Segment.Id && a.Segment.Name == b.Segment.Name
                              && a.Segment.Flying == b.Segment.Flying && a.Segment.StartAnchor == b.Segment.StartAnchor
                              && a.Segment.Points.Count == b.Segment.Points.Count;
                for (var p = 0; p < Math.Min(a.Segment.Points.Count, b.Segment.Points.Count); p++)
                {
                    sameFields &= a.Segment.Points[p] == b.Segment.Points[p];
                }
            }
        }

        check(sameFields, $"读回的台账逐字段相等（{loaded.Count} 条 / 四条路线）");
        var bare = loaded.Get("r-bare", 0);
        check(bare is { Id: "", RecordedAtUtc: "", Segment.Id: "", Segment.Name: "" } && bare.Note is null,
            "空字符串字段存得下也读得回（不被当成缺字段报坏文件）");
        loaded.Save(bookPath2);
        check(File.ReadAllBytes(bookPath2).SequenceEqual(bytes), "重启后（Load 再 Save）字节仍一致");

        // 7. 坏文件：明确报 segment-book-bad:<detail>，不返回半份台账
        var brokenPath = Path.Combine(root, "broken.json");
        File.WriteAllText(brokenPath, "{ broken");
        check(Throws<SegmentBookException>(() => SegmentBook.Load(brokenPath), "segment-book-bad:bad-json"),
            "坏文件的错误码是 segment-book-bad:bad-json");
        check(Throws<SegmentBookException>(() => SegmentBook.Load(Path.Combine(root, "nope.json")), "segment-book-bad:missing"),
            "文件不存在报 segment-book-bad:missing");

        // 8. 删除：删掉一段之后组线必须重新报缺段，而不是拿旧缓存凑一条路线
        var removable = new SegmentBook();
        removable.Upsert(new RecordedSegment("rec-r0", "r-del", 0, Seg("seg-d0", P("a", 0, 0), P("b", 10, 0)), "2025-03-09T04:00:00Z", null));
        removable.Upsert(new RecordedSegment("rec-r1", "r-del", 1, Seg("seg-d1", P("b", 10, 0), P("c", 20, 0)), "2025-03-09T04:10:00Z", null));
        check(removable.ToRoute("r-del", "可删路线", "nav-test", 1, segmentCount: 2).Segments.Count == 2, "删除前能拼出两段");
        check(removable.Remove("r-del", 1) && removable.Count == 1, $"删掉第 1 段（剩 {removable.Count} 条）");
        check(!removable.Remove("r-del", 1), "重复删除返回 false");
        check(Throws<SegmentBookException>(
                () => removable.ToRoute("r-del", "可删路线", "nav-test", 1, segmentCount: 2), "segment-missing:1"),
            "声明两段但只剩一段时报 segment-missing:1（删掉末尾一段不许静默变短）");

        // 声明段数少于已录段数同样要报：多出来的段会被悄悄丢掉，与"悄悄少一段"是同一个病
        var extra = new SegmentBook();
        for (var i = 0; i < 3; i++)
        {
            extra.Upsert(new RecordedSegment($"rec-x{i}", "r-extra", i,
                Seg($"seg-x{i}", P($"a{i}", i * 10, 0), P($"b{i}", (i * 10) + 5, 0)), "2025-03-09T05:00:00Z", null));
        }

        check(Throws<SegmentBookException>(() => extra.ToRoute("r-extra", "多段路线", "nav-test", 1, segmentCount: 2),
                "segment-count-mismatch:3"),
            "声明的段数少于已录段数时报 segment-count-mismatch:3");
    }

    private static bool Throws<T>(Action action, string expectedCode) where T : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (T ex)
        {
            return expectedCode.Length == 0 || ex.Message.StartsWith(expectedCode, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static RoutePoint P(string id, double x, double z, double radius = 2.5) =>
        new(id, x, z, RoutePointKind.Waypoint, 0, radius);

    private static RouteSegment Seg(string id, params RoutePoint[] points) => new(id, id, points);

    private static NavGrid RectGrid(int size)
    {
        var grid = new NavGrid(size, size, 0, 0);
        grid.FillRect(0, 0, size - 1, size - 1, true);
        return grid;
    }

    /// <summary>6 米/秒、0.1 秒一帧的运动学替身（与 2-3 的 RouteAssertions 同一套推演口径）。</summary>
    private static (List<RouteDecision> Decisions, Vec2 Position, double Elapsed) Simulate(RouteExecutor executor, Vec2 start)
    {
        const double dt = 0.1;
        const double speed = 6.0;
        const double turnRate = 720.0;

        var decisions = new List<RouteDecision>();
        var position = start;
        var facing = 0.0;
        var time = 0.0;

        for (var step = 0; step < 4000; step++)
        {
            var decision = executor.Advance(position, facing, time);
            decisions.Add(decision);
            if (decision.Status != RouteRunStatus.Running) break;

            var steering = decision.Steering;
            var yaw = Math.Clamp(steering.YawDeltaDegrees, -turnRate * dt, turnRate * dt);
            facing = PurePursuit.NormalizeDegrees(facing + yaw);

            if (!steering.RotateOnly)
            {
                var radians = facing * Math.PI / 180.0;
                var forward = new Vec2(Math.Cos(radians), Math.Sin(radians)) * steering.Forward;
                var strafe = new Vec2(Math.Cos(radians + (Math.PI / 2)), Math.Sin(radians + (Math.PI / 2))) * steering.Strafe;
                var move = forward + strafe;
                if (move.Length > 1e-9) position += move.Normalized() * speed * dt;
            }

            time += dt;
        }

        return (decisions, position, time);
    }
}
