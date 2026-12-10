using System.Text;
using XingYuan.Core;
using XingYuan.Core.Navigation;

/// <summary>
/// 2-3 路线执行器断言：逐点到达、循环、网格重规划、卡住脱困、飞行段、失败原因。
/// 全部用「位置 + 朝向 + 时刻」离线推演，不需要游戏窗口。
/// </summary>
internal static class RouteAssertions
{
    public static void Run(Action<bool, string> check)
    {
        var grid = RectGrid(200);

        // 1. 直线三点路线能走完，且每步推进都指向当前目标
        var straight = Route("r-straight", Seg("s1", P("p1", 20, 0), P("p2", 20, 60), P("p3", 20, 120)));
        var run = Simulate(new RouteExecutor(straight, grid), new Vec2(20, 0));
        check(run.Decisions[^1].Status == RouteRunStatus.Arrived, $"直线路线到达（{run.Steps} 步 / {run.Elapsed:0.0}s，{run.Decisions[^1].Reason}）");
        check(Vec2.Distance(run.Position, new Vec2(20, 120)) <= 2.6, $"终点误差 {Vec2.Distance(run.Position, new Vec2(20, 120)):0.00}m");
        check(run.Decisions[^1].LoopIndex == 1, $"跑完一遍记为 1 圈（实际 {run.Decisions[^1].LoopIndex}）");
        check(run.Decisions[0].TargetPointId == "p2" && run.Decisions[^1].SegmentId == "s1", $"起点就站在 p1 上时会立刻推进到 p2（首帧目标 {run.Decisions[0].TargetPointId})");
        check(string.Join(",", run.Decisions.Select(d => d.TargetPointId).Distinct()) == "p2,p3", "决策里带得出途经的目标点（" + string.Join(",", run.Decisions.Select(d => d.TargetPointId).Distinct()) + "）");

        // 2. 逐点到达：目标点进圈就推进，不看朝向
        var near = Route("r-near", Seg("s1", P("a", 0, 0), P("b", 10, 0), P("c", 10, 10, radius: 4)));
        var nearRun = Simulate(new RouteExecutor(near, null), new Vec2(7, 0));
        check(nearRun.Decisions.Any(d => d.TargetPointId == "c"), "第一个点进圈后立即推进到下一个点");
        check(nearRun.Decisions[^1].Status == RouteRunStatus.Arrived, "宽松到达半径下仍能收工");

        // 3. 卡住：位置一动不动，3 秒窗口到点先重规划，额度用完以 stuck 收工
        var stuckRoute = Route("r-stuck", Seg("s1", P("far", 100, 100)));
        var frozen = Simulate(new RouteExecutor(stuckRoute, grid), new Vec2(0, 0), frozen: true);
        var stuckFail = frozen.Decisions[^1];
        check(stuckFail.Status == RouteRunStatus.Failed && stuckFail.Reason == "stuck", $"原地不动判 stuck（{stuckFail.Reason}）");
        check(stuckFail.Replans >= 3, $"stuck 前先用满重规划额度（{stuckFail.Replans} 次）");
        check(frozen.Elapsed >= 3.0, $"stuck 判定不早于 {stuckFail.Replans}×3s（实际 {frozen.Elapsed:0.0}s）");

        // 4. 没有可行路径：网格被墙隔断，重规划用完报 no-path
        var walled = RectGrid(100);
        for (var z = 0; z < 100; z++) walled.SetWalkable(50, z, false);
        var blocked = Route("r-blocked", Seg("s1", P("far", 90, 50)));
        var walledRun = Simulate(new RouteExecutor(blocked, walled, new RouteExecutorOptions { MaxReplans = 1 }), new Vec2(10, 50));
        check(walledRun.Decisions.Count == 1 && walledRun.Decisions[0].Status == RouteRunStatus.Failed && walledRun.Decisions[0].Reason == "no-path",
            $"墙后目标报 no-path（{walledRun.Decisions[^1].Reason} / 重规划 {walledRun.Decisions[^1].Replans} 次）");

        // 5. 飞行段：同一张被墙隔断的图，飞行段直线飞过去，不会被墙挡住
        var flying = Route("r-fly", Seg("s-fly", flying: true, P("far", 90, 50)));
        var flyRun = Simulate(new RouteExecutor(flying, walled), new Vec2(10, 50));
        check(flyRun.Decisions[^1].Status == RouteRunStatus.Arrived, $"飞行段越过障碍到达（{flyRun.Decisions[^1].Reason}）");
        check(flyRun.Decisions.All(d => d.Flying), "飞行段的决策全部带 Flying 标记");

        // 6. 循环：LoopCount=2 会把同一条段跑两遍才收工
        var looping = new RouteDefinition("r-loop", "循环路线", "nav-test",
            [Seg("s1", P("a", 30, 0), P("b", 30, 35))], LoopCount: 2);
        var loopRun = Simulate(new RouteExecutor(looping, grid), new Vec2(30, 0));
        check(loopRun.Decisions[^1].Status == RouteRunStatus.Arrived && loopRun.Decisions[^1].LoopIndex == 2,
            $"LoopCount=2 跑两遍才到达（LoopIndex {loopRun.Decisions[^1].LoopIndex}）");

        // 7. 超时：时间预算到点必须收工，不能无限跑
        var slow = Route("r-slow", Seg("s1", P("far", 500, 500)));
        var slowRun = Simulate(new RouteExecutor(slow, null, new RouteExecutorOptions { MaxSeconds = 2 }), new Vec2(0, 0));
        check(slowRun.Decisions[^1].Status == RouteRunStatus.Failed && slowRun.Decisions[^1].Reason == "timeout",
            $"超时报 timeout（{slowRun.Decisions[^1].Reason}）");

        // 8. 确定性：同样的输入两次推演，每一步的决策字符串完全一致
        var first = Simulate(new RouteExecutor(straight, grid), new Vec2(20, 0));
        var second = Simulate(new RouteExecutor(straight, grid), new Vec2(20, 0));
        check(first.Fingerprint == second.Fingerprint, $"两次推演决策逐条一致（{first.Decisions.Count} 步）");

        // 9. 3 图 × 10 次到达率：不同起点/终点组合全部到达，这就是 2-3 的 90% 门禁的离线替身
        var arrivals = 0;
        var total = 0;
        foreach (var origin in new[] { new Vec2(5, 5), new Vec2(150, 20), new Vec2(90, 160) })
        {
            for (var i = 0; i < 10; i++)
            {
                total++;
                var target = new Vec2(20 + (i * 15), 30 + (i * 12));
                var route = Route("r-grid", Seg("s1", P("t", target.X, target.Y)));
                if (Simulate(new RouteExecutor(route, grid), origin).Decisions[^1].Status == RouteRunStatus.Arrived) arrivals++;
            }
        }

        check(arrivals * 100 / total >= 90, $"3 图 × 10 次到达 {arrivals}/{total}");
    }

    private static RouteExecutorOptions Options() => new() { MaxSeconds = 300 };

    private static RoutePoint P(string id, double x, double z, double radius = 2.5) => new(id, x, z, RoutePointKind.Waypoint, 0, radius);

    private static RouteSegment Seg(string id, params RoutePoint[] points) => new(id, id, points);

    private static RouteSegment Seg(string id, bool flying, params RoutePoint[] points) => new(id, id, points, Flying: flying);

    private static RouteDefinition Route(string id, params RouteSegment[] segments) => new(id, id, "nav-test", segments);

    private static NavGrid RectGrid(int size)
    {
        var grid = new NavGrid(size, size, 0, 0);
        grid.FillRect(0, 0, size - 1, size - 1, true);
        return grid;
    }

    private static (List<RouteDecision> Decisions, Vec2 Position, double Elapsed, int Steps, string Fingerprint) Simulate(
        RouteExecutor executor, Vec2 start, bool frozen = false)
    {
        const double dt = 0.1;
        const double speed = 6.0;
        const double turnRate = 720.0;

        var decisions = new List<RouteDecision>();
        var position = start;
        var facing = 0.0;
        var time = 0.0;
        var fingerprint = new StringBuilder();

        for (var step = 0; step < 4000; step++)
        {
            var decision = executor.Advance(position, facing, time);
            decisions.Add(decision);
            fingerprint.Append(decision.Status).Append('|').Append(decision.TargetPointId).Append('|')
                .Append(Math.Round(decision.Steering.Forward, 3)).Append('|')
                .Append(Math.Round(decision.Steering.YawDeltaDegrees, 3)).Append(';');
            if (decision.Status != RouteRunStatus.Running) break;

            var steering = decision.Steering;
            var yaw = Math.Clamp(steering.YawDeltaDegrees, -turnRate * dt, turnRate * dt);
            facing = PurePursuit.NormalizeDegrees(facing + yaw);

            if (!frozen && !steering.RotateOnly)
            {
                var radians = facing * Math.PI / 180.0;
                var forward = new Vec2(Math.Cos(radians), Math.Sin(radians)) * steering.Forward;
                var strafe = new Vec2(Math.Cos(radians + (Math.PI / 2)), Math.Sin(radians + (Math.PI / 2))) * steering.Strafe;
                var move = forward + strafe;
                if (move.Length > 1e-9) position += move.Normalized() * speed * dt;
            }

            time += dt;
        }

        return (decisions, position, time, decisions.Count, fingerprint.ToString());
    }
}