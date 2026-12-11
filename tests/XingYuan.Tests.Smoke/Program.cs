using System.Runtime.InteropServices;
using System.Text;
using XingYuan.Core;
using XingYuan.Core.Capture;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Input;
using XingYuan.Core.Ipc;
using XingYuan.Core.Logging;
using XingYuan.Core.Navigation;
using XingYuan.Core.Replay;
using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

Console.OutputEncoding = Encoding.UTF8;

// 测试窗口与 Worker 必须在同一套 DPI 语义下：Worker 是 per-monitor v2，
// 客户端不设的话 125% 缩放下“窗口客户区 1280x720”会变成 1600x900，尺寸断言全错。
TestWindow.EnableDpiAwareness();

// 1-10：--data <dir> 让集成场景与探针跟到 Worker 的临时数据目录；不传就还是正式目录（老命令不变）。
TestPaths.UseDataArgument(args);

// P3 单组入口：--suite=<组> / --p3-bench=<组>。没有这两个参数时返回 null，继续走原来的全量路径。
if (P3Suites.TryRun(args) is { } p3ExitCode) return p3ExitCode;

// 集成模式：--pipe <name> 连真实 Worker，发指令、收心跳，用来验证 IPC 闭环（不需要游戏在跑）。
var pipeArgIndex = Array.FindIndex(args, a => a == "--pipe");
if (pipeArgIndex >= 0 && pipeArgIndex + 1 < args.Length)
{
    var scenario = args.FirstOrDefault(a => a.StartsWith("--scenario=", StringComparison.Ordinal))?.Split('=')[1];
    return await RunClientAsync(args[pipeArgIndex + 1], scenario);
}

// 引导集回放：--eval-scenes <gray 目录> --anchors <anchors.json>
// 用离线导出的 Gray8 裸帧跑真实分类器，避免“Python 里另写一套相似度”导致两边结论对不上。
var evalIndex = Array.FindIndex(args, a => a == "--eval-scenes");
if (evalIndex >= 0 && evalIndex + 1 < args.Length)
{
    var anchorsArg = args.FirstOrDefault(a => a.StartsWith("--anchors=", StringComparison.Ordinal))?.Split('=')[1];
    if (anchorsArg is null)
    {
        Console.WriteLine("--eval-scenes 需要 --anchors=<path>");
        return 2;
    }

    return EvalScenes(args[evalIndex + 1], anchorsArg, args.Contains("--verbose"));
}

// 识别热路径的分配测量：判定“每帧还有多少垃圾”，供评审看资源占用。
var benchIndex = Array.FindIndex(args, a => a == "--bench-scenes");
if (benchIndex >= 0 && benchIndex + 1 < args.Length)
{
    var anchorsArg = args.FirstOrDefault(a => a.StartsWith("--anchors=", StringComparison.Ordinal))?.Split('=')[1];
    if (anchorsArg is null)
    {
        Console.WriteLine("--bench-scenes 需要 --anchors=<path>");
        return 2;
    }

    return BenchScenes(args[benchIndex + 1], anchorsArg);
}

// 交互模板生成：把 20 类合成模板写成 data/scenes/interact.json。
// 和测试共用同一份生成代码，保证“门禁里测的模板”就是“包里发的模板”。
if (args.Contains("--make-interact-templates"))
{
    var target = args.FirstOrDefault(a => a.StartsWith("--out=", StringComparison.Ordinal))?.Split('=')[1]
                 ?? Path.Combine("data", "scenes", "interact.json");
    Console.WriteLine($"wrote {PickupFixtures.WriteTemplates(target)}");
    return 0;
}

// 1-9：强杀恢复断言的子进程入口（只给测试自己用，形如 --store-child=sqlite:C:\tmp\x）。
var storeChild = args.FirstOrDefault(a => a.StartsWith("--store-child=", StringComparison.Ordinal));
if (storeChild is not null) return RunStoreAssertions.RunChild(storeChild.Split('=', 2)[1]);

// 1-9：一次性导入计时入口（形如 --bench-import=<临时数据目录>，里面要有 runs\ 旧台账）。
// 一次性导入跑在 Worker 构造函数里、压着 App 的 10 秒握手，历史变大后必须有实测数字，
// 不能只在真实库上“看它没报错”就当成通过。指向正式库会把真库改写，只许给临时副本用。
var benchImport = args.FirstOrDefault(a => a.StartsWith("--bench-import=", StringComparison.Ordinal));
if (benchImport is not null) return RunStoreAssertions.BenchImport(benchImport.Split('=', 2)[1]);
// 2-1：地图数据管线命令行入口（源目录 → 校验 → 修正 → 产物 + 清单）。
if (MapCli.TryRun(args) is { } mapExitCode) return mapExitCode;


var failures = new List<string>();

void Check(bool condition, string name)
{
    if (condition)
    {
        Console.WriteLine($"  ok   {name}");
    }
    else
    {
        Console.WriteLine($"  FAIL {name}");
        failures.Add(name);
    }
}

Console.WriteLine("1) 几何");
Check(Vec2.Distance(new Vec2(0, 0), new Vec2(3, 4)) == 5, "两点距离");
Check(new Vec2(3, 4).Normalized().Length is > 0.999 and < 1.001, "单位化");
var rect = new RectI(10, 20, 100, 50).Intersect(new RectI(50, 0, 200, 100));
Check(rect == new RectI(50, 20, 60, 50), "矩形相交");

Console.WriteLine("2) 帧池：3 槽复用 + 最新帧引用");
using (var pool = new FramePool(3))
{
    var frame = pool.Rent(1920 * 1080 * 3);
    Check(frame is not null, "租到可写槽位");
    pool.Publish(frame!, new FrameMeta(0, Clock.NowTicks(), new RectI(0, 0, 1920, 1080), 1920, 1080, 1920 * 3, PixelFormat.Bgr24));
    Check(pool.TryGetLatest(out var lease1), "拿到最新帧");
    Check(lease1.Meta.Width == 1920, "帧宽正确");
    Check(pool.TryGetLatest(out var lease2), "可被第二个消费方共享");
    lease1.Dispose();
    Check(pool.TryGetLatest(out var lease3), "释放一个引用后仍可取");
    lease2.Dispose();
    lease3.Dispose();
}

Console.WriteLine("3) IPC 分帧");
using (var ms = new MemoryStream())
{
    var sent = WireMessage.Command(7, Methods.StartTask, new System.Text.Json.Nodes.JsonObject { ["taskId"] = "capture.smoke" });
    await PipeFraming.WriteAsync(ms, sent);
    ms.Position = 0;
    var received = await PipeFraming.ReadAsync(ms);
    Check(received is { Kind: Kinds.Command, RequestId: 7, Method: Methods.StartTask }, "命令往返一致");
}

Console.WriteLine("4) 纯追踪");
{
    var path = new[] { new Vec2(0, 0), new Vec2(10, 0), new Vec2(10, 10) };
    var pursuit = new PurePursuit(lookaheadMeters: 4, arriveRadius: 2);
    var cmd = pursuit.Compute(path, new Vec2(-8, 0), facingDegrees: 0, targetIndex: 0);
    Check(!cmd.Arrived && cmd.Forward > 0.5 && Math.Abs(cmd.YawDeltaDegrees) < 5, "朝目标前进");
    var turned = pursuit.Compute(path, new Vec2(-8, 0), facingDegrees: 170, targetIndex: 0);
    Check(turned.RotateOnly && turned.Forward == 0, "航向误差大时只转向");

    // 逐点到达：路线上的交互点也是终点，不能只看折线最后一点。
    var atWaypoint = pursuit.Compute(path, new Vec2(10, 0), facingDegrees: 0, targetIndex: 1);
    Check(atWaypoint.Arrived && atWaypoint.TargetIndex == 1, "逐点到达判定");

    // 长直段回归：站在线上、目标点在前方时，必须朝前，旧实现会朝后走。
    var straight = new[] { new Vec2(0, 0), new Vec2(40, 0) };
    var onLine = pursuit.Compute(straight, new Vec2(20, 0), facingDegrees: 0, targetIndex: 0);
    Check(!onLine.RotateOnly && onLine.Forward > 0.5, "长直段不倒退");

    var arrived = pursuit.Compute(path, new Vec2(10, 10), facingDegrees: 0, targetIndex: 2);
    Check(arrived.Arrived, "到达终点");
}

Console.WriteLine("5) 路线几何");
{
    var line = new[] { new Vec2(0, 0), new Vec2(20, 0) };
    var (index, projected, distance) = RouteGeometry.ProjectOnto(line, new Vec2(10, 5));
    Check(index == 0 && Math.Abs(projected.X - 10) < 0.01 && Math.Abs(distance - 5) < 0.01, "投影到折线");
    Check(Math.Abs(RouteGeometry.RemainingDistance(line, new Vec2(10, 0)) - 10) < 0.01, "剩余距离");
    // 单点路线以前会越界索引 index+1，这里确认不崩且距离合理。
    Check(Math.Abs(RouteGeometry.RemainingDistance(new[] { new Vec2(3, 4) }, new Vec2(0, 0)) - 5) < 0.01, "单点路线不越界");
}

Console.WriteLine("6) A* 寻路");
{
    var grid = new NavGrid(32, 32, 0, 0);
    grid.FillRect(0, 0, 32, 32, true);
    grid.FillRect(10, 0, 4, 20, false); // 中间一堵墙，必须绕
    var path = grid.FindPath(new Vec2(2, 10), new Vec2(25, 10));
    Check(path.Count > 2, "墙挡路时能绕行");
    var direct = new NavGrid(32, 32, 0, 0);
    direct.FillRect(0, 0, 32, 32, true);
    var straight = direct.FindPath(new Vec2(2, 2), new Vec2(10, 2));
    Check(straight.Count >= 2 && straight[^1].X > 9.9, "空地图直连");
}

Console.WriteLine("7) 任务图");
{
    var log = new AgentLog(Path.Combine(Path.GetTempPath(), "xingyuan-test-logs"), "test", recentLimit: 100, toConsole: false);
    var store = new JsonlRunStore(Path.Combine(Path.GetTempPath(), "xingyuan-test-runs"));
    using var frames = new FakeFrameSource();
    frames.PushFrame(1920, 1080, 100); // 运行器现在会等首帧，没帧的任务直接 no-first-frame 失败
    var input = new InputArbiter(new FakeInput());
    var ctx = new TaskContext("run-test", frames, input, store, log, () => PositionSnapshot.Unknown);
    var runner = new TaskRunner(log);

    var executed = new List<string>();
    var graph = new TaskGraph("t.test", "测试", TaskCategory.Utility, new SequenceNode("root", new TaskNode[]
    {
        new ActionNode("a1", (_, _) => { executed.Add("a1"); return Task.FromResult(ActionResult.Success); }),
        new DecisionNode("d1", _ => true,
            new ActionNode("a2-true", (_, _) => { executed.Add("a2"); return Task.FromResult(ActionResult.Success); })),
        new ActionNode("a3", (_, _) => Task.FromResult(ActionResult.Fail("随机制造失败", needsRecovery: true))),
        new ActionNode("a4-should-not-run", (_, _) => { executed.Add("a4"); return Task.FromResult(ActionResult.Success); }),
    }));

    var outcome = await runner.RunAsync(graph, ctx, CancellationToken.None);
    Check(outcome.Status == TaskRunStatus.Failed, "失败被识别为 Failed");
    Check(executed.Count == 2 && !executed.Contains("a4"), "失败后不再继续后续节点");
    Check(store.LoadCheckpoints("run-test").Any(c => c.StepId == "a1"), "检查点落盘");

    using var lease = input.Acquire("t1", TimeSpan.FromMilliseconds(1));
    Check(lease is not null, "第一条租约成功");
}

Console.WriteLine("8) 帧健康检查");
{
    using var frames = new FakeFrameSource();
    frames.PushFrame(1920, 1080, brightness: 120);
    frames.TryGetLatest(out var lease);
    frames.TryGetLatest(out var lease2);
    using var ctx = new FrameContext(lease);
    Check(FrameHealth.IsUsable(ctx, out _), "正常帧可用");
    lease2.Dispose();
    lease.Dispose();
}

Console.WriteLine("9) 时钟统一 / 坐标换算 / 输入守门 / 令牌");
{
    // 时间戳必须是同一套刻度：混用 TickCount64 会让帧龄算成负数或巨大数。
    var meta = new FrameMeta(1, Clock.NowTicks(), new RectI(0, 0, 1920, 1080), 1920, 1080, 1920 * 3, PixelFormat.Bgr24);
    Check(meta.IsFresh(Clock.NowTicks()), "新帧在 Clock 刻度下是新鲜的");
    Check(!meta.IsFresh(Clock.NowTicks() + Clock.MsToTicks(10_000)), "10 秒前的帧不新鲜");

    // 客户区不在 (0,0) 时，帧内像素要加上客户区原点才是屏幕坐标。
    var client = new RectI(100, 200, 1920, 1080);
    var screen = Coordinates.FrameToScreen(client, 300, 400);
    Check(Math.Abs(screen.X - 400) < 0.01 && Math.Abs(screen.Y - 600) < 0.01, "帧像素→屏幕坐标");
    var back = Coordinates.ScreenToFrame(client, 400, 600);
    Check(Math.Abs(back.X - 300) < 0.01, "屏幕坐标→帧像素可逆");
    Check(Coordinates.IsStandardAspect(1920, 1080), "16:9 判定通过");
    Check(!Coordinates.IsStandardAspect(1920, 1200), "16:10 判定为非标准");
    Check(Coordinates.ClampRoi(new RectI(1900, 1000, 100, 100), 1920, 1080) == new RectI(1900, 1000, 20, 80), "越界 ROI 被裁");

    // 输入守门：目标窗口失焦时必须拒绝，而不是把点击打出去。
    var arbiter = new InputArbiter(new FakeInput());
    arbiter.Preflight = () => (false, "not-foreground");
    using var lease = arbiter.Acquire("t-guard", TimeSpan.FromMilliseconds(200));
    Check(lease is not null, "守门场景下仍能拿到租约");
    var blocked = false;
    try
    {
        lease!.KeyPress(0x57);
    }
    catch (InputBlockedException ex)
    {
        blocked = ex.Reason == "not-foreground";
    }

    Check(blocked, "失焦时输入被拦截");
    arbiter.Preflight = () => (true, "ok");
    lease!.KeyPress(0x57); // 不抛即通过
    Check(true, "前台时输入放行");

    // 管道令牌：同一目录两次读到同一个值，且长度固定，用于让管道名不可猜。
    var tokenDir = Path.Combine(Path.GetTempPath(), "xingyuan-token-test");
    var tokenA = PipeToken.LoadOrCreate(tokenDir);
    var tokenB = PipeToken.LoadOrCreate(tokenDir);
    Check(tokenA == tokenB && tokenA.Length == 32, "令牌稳定且为 32 位十六进制");
    Check(Protocol.PipeName("u", tokenA) != Protocol.PipeName("u", tokenB + "x"), "令牌参与管道名");

    // 台账批量化：连续写多步后文件里应有全部行，且 run.end 后句柄已关闭（可被独占打开）。
    var runDir = Path.Combine(Path.GetTempPath(), "xingyuan-runstore-test");
    var store = new JsonlRunStore(runDir);
    var runId = $"r{Guid.NewGuid():N}";
    store.RunStarted("t.ledger", runId);
    for (var i = 0; i < 64; i++) store.Step(runId, $"s{i}", TaskRunStatus.Succeeded);
    store.RunFinished(runId, TaskRunStatus.Succeeded);
    var lines = File.ReadAllLines(store.RunFile(runId));
    Check(lines.Length == 66, "台账 64 步 + 起止共 66 行");
    var exclusive = false;
    try
    {
        using var _ = new FileStream(store.RunFile(runId), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        exclusive = true;
    }
    catch (IOException)
    {
        exclusive = false;
    }

    Check(exclusive, "run 结束后文件句柄已释放");

    // Job Object：挂在带 KILL_ON_JOB_CLOSE 的作业上的子进程，作业句柄一关必须死。
    // 这条是“App 崩溃后 Worker 不能常驻”的唯一真实验证点。
    var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
    {
        FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
        Arguments = "/c ping -n 30 127.0.0.1 > nul",
        UseShellExecute = false,
        CreateNoWindow = true,
    });
    using (var job = new JobObject())
    {
        Check(child is not null && job.TryAssign(child.Id), "子进程加入 Job Object");
        Check(!child!.HasExited, "关闭前子进程存活");
    }

    Check(child!.WaitForExit(2000), "Job 句柄关闭后子进程被内核回收");
}


Console.WriteLine("10) 并行节点输入围栏 / 续跑策略拒绝");
{
    var log = new AgentLog(Path.Combine(Path.GetTempPath(), "xingyuan-test-logs"), "test", recentLimit: 100, toConsole: false);
    var store = new JsonlRunStore(Path.Combine(Path.GetTempPath(), "xingyuan-test-runs"));
    using var frames = new FakeFrameSource();
    var input = new InputArbiter(new FakeInput());
    var runner = new TaskRunner(log);

    frames.PushFrame(1920, 1080, 90);
    // 并行分支里发键必须被拒（否则两个分支的交错按键会让游戏收到乱序输入）。
    var ctx = new TaskContext($"run-par-{Guid.NewGuid():N}", frames, input, store, log, () => PositionSnapshot.Unknown);
    var graph = new TaskGraph("t.parallel", "并行", TaskCategory.Utility, new ParallelNode("par", new TaskNode[]
    {
        new ActionNode("wants-input", (c, _) =>
        {
            c.InputLease?.KeyPress(0x57);
            return Task.FromResult(ActionResult.Success);
        }),
        new WaitNode("wait", TimeSpan.FromMilliseconds(50)),
    }));

    var outcome = await runner.RunAsync(graph, ctx, CancellationToken.None);
    Check(outcome.Status == TaskRunStatus.Failed && outcome.Reason!.Contains("parallel-input"), "并行分支发键被拒");

    // 断点续跑未实现：请求它必须失败，而不是静默从头跑。
    var ctx2 = new TaskContext($"run-resume-{Guid.NewGuid():N}", frames, input, store, log, () => PositionSnapshot.Unknown);
    var graph2 = new TaskGraph("t.resume", "续跑", TaskCategory.Utility,
        new ActionNode("noop", (_, _) => Task.FromResult(ActionResult.Success)),
        new TaskOptions { Resume = ResumePolicy.FromLastCheckpoint });
    var outcome2 = await runner.RunAsync(graph2, ctx2, CancellationToken.None);
    Check(outcome2.Status == TaskRunStatus.Failed && outcome2.Reason == "resume-no-checkpoint", "声明续跑但没有检查点时必须明确拒绝");
}

Console.WriteLine("11) 暂停闸门 / 配置补丁 / 在途请求表");
{
    var pause = new PauseToken();
    Check(!pause.IsPaused, "初始未暂停");
    pause.Pause();
    Check(pause.IsPaused, "Pause 后标记为真");
    var waiting = pause.WaitIfPausedAsync(CancellationToken.None);
    Check(!waiting.IsCompleted, "暂停中任务挂起");
    pause.Resume();
    Check(await Task.WhenAny(waiting, Task.Delay(1000)) == waiting, "Resume 后挂起被唤醒");
    Check(!pause.IsPaused, "Resume 后标记清除");
    // 取消不能污染闸门：下次还要能用。
    pause.Pause();
    using var cts = new CancellationTokenSource();
    var canceled = pause.WaitIfPausedAsync(cts.Token);
    cts.Cancel();
    var threw = false;
    try { await canceled; } catch (OperationCanceledException) { threw = true; }
    Check(threw, "取消会打断等待");
    pause.Resume();
    await pause.WaitIfPausedAsync(CancellationToken.None);
    Check(!pause.IsPaused, "取消后闸门仍可复用");

    // 运行所有权（RunOwnership）：Stop / F10 之后，晚到的收尾不再有权写状态字。
    // 这三条守的是 0-8 评审 M3：回放被 Stop 取消后，它的 finally 不能把随后新任务的 running 改回 idle。
    var ownership = new RunOwnership();
    var epoch1 = ownership.Begin();
    var wrote1 = false;
    Check(ownership.TryEnd(epoch1, () => wrote1 = true) && wrote1, "持有代次时收尾生效");

    var epoch2 = ownership.Begin();
    ownership.Invalidate(); // 等价于 Stop / F10 接管状态
    var lateWrote = false;
    Check(!ownership.TryEnd(epoch2, () => lateWrote = true) && !lateWrote,
        "代次被 Stop 推进后，晚到的收尾被拒且不提交");

    var epoch3 = ownership.Begin();
    ownership.Invalidate();
    ownership.Invalidate();
    var epoch4 = ownership.Begin();
    var wrote4 = false;
    Check(epoch4 > epoch3 && ownership.TryEnd(epoch4, () => wrote4 = true) && wrote4,
        "代次单调递增，反复 Stop 之后新运行仍能正常收尾");

    var current = new CaptureOptions { TargetFps = 30, Mode = CaptureMode.BitBlt };
    Check(CaptureConfig.TryApply(new System.Text.Json.Nodes.JsonObject { ["targetFps"] = 15 }, current, out var next15, out _)
          && next15.TargetFps == 15, "合法 fps 补丁生效");
    Check(!CaptureConfig.TryApply(new System.Text.Json.Nodes.JsonObject { ["targetFps"] = 500 }, current, out _, out var errFps)
          && errFps == "targetFps-out-of-range", "非法 fps 被拒绝");
    Check(!CaptureConfig.TryApply(new System.Text.Json.Nodes.JsonObject { ["fps"] = 30 }, current, out _, out var errKey)
          && errKey == "unknown-key:fps", "未知键被拒绝");
    Check(CaptureConfig.TryApply(new System.Text.Json.Nodes.JsonObject
          {
              ["region"] = new System.Text.Json.Nodes.JsonObject { ["x"] = 10, ["y"] = 20, ["w"] = 100, ["h"] = 50 },
          }, current, out var nextRegion, out _) && nextRegion.Region == new RectI(10, 20, 100, 50), "region 补丁生效");
    Check(CaptureConfig.TryApply(new System.Text.Json.Nodes.JsonObject { ["region"] = null }, current, out var nextFull, out _)
          && nextFull.Region is null, "region=null 恢复全屏");

    var tracker = new RequestTracker();
    var now = Clock.NowTicks();
    tracker.Track(1, Methods.QueryState, now, TimeSpan.FromSeconds(1));
    tracker.Track(2, Methods.Stop, now, TimeSpan.FromSeconds(1));
    Check(tracker.Complete(1), "回包摘除在途记录");
    Check(!tracker.Complete(1), "重复回包不重复摘除");
    Check(tracker.TakeExpired(now) is null, "未到期不算超时");
    var expired = tracker.TakeExpired(now + Clock.MsToTicks(1100));
    Check(expired is { Id: 2 }, "到期请求被取出");
    Check(tracker.Count == 0, "超时后表为空");
}

Console.WriteLine("12) 看门狗两段判定与退避");
{
    var wd = new WorkerWatchdog(suspectAfterSeconds: 2.0, probeTimeoutSeconds: 0.6, maxRestarts: 3, windowSeconds: 300);
    var t = 0.0;

    // 心跳新鲜：不动作
    Check(wd.Observe(0.5, t) == WatchdogVerdict.Healthy, "心跳新鲜时 Healthy");
    // 2.6s 无心跳：只探活，不判死
    t = 2.6;
    Check(wd.Observe(2.6, t) == WatchdogVerdict.Probe, "2.6s 触发 Probe");
    Check(wd.IsSuspect, "进入疑似状态");
    // 探活还没超时：继续等
    t = 3.0;
    Check(wd.Observe(3.0, t) == WatchdogVerdict.Healthy, "探活等待期内不判死");
    // 探活超时：确认失联
    t = 3.5;
    Check(wd.Observe(3.5, t) == WatchdogVerdict.ConfirmLost, "探活超时判 ConfirmLost");
    Check(!wd.IsSuspect, "判定后疑似状态清除");

    // 心跳回来则撤销疑似（不会误杀）
    var wd2 = new WorkerWatchdog();
    Check(wd2.Observe(3.0, 3.0) == WatchdogVerdict.Probe, "心跳中断触发探活");
    wd2.OnHeartbeat();
    Check(wd2.Observe(0.2, 3.2) == WatchdogVerdict.Healthy && !wd2.IsSuspect, "心跳恢复撤销疑似");

    // 退避：窗口内第 4 次不再自动重启
    var wd3 = new WorkerWatchdog();
    for (var i = 0; i < 3; i++) wd3.OnRestarted(i * 10.0);
    Check(wd3.RestartsInWindow(30) == 3, "窗口内记 3 次重启");
    Check(wd3.Observe(3.0, 30.0) == WatchdogVerdict.Probe, "仍先探活");
    Check(wd3.Observe(4.0, 31.0) == WatchdogVerdict.Backoff, "超限改判 Backoff");
    // 窗口滑过之后重新允许
    Check(wd3.RestartsInWindow(400) == 0, "滑出窗口后计数清零");
}

Console.WriteLine("13) 像素打包 / 配置新键");
{
    // BGRA → BGR24：带 padding 的行必须按 stride 跳，否则第二行起全部错位（真机上表现为“下半屏串色”）。
    const int width = 3, height = 2;
    const int stride = width * 4 + 8; // 人为加 padding
    var source = new byte[stride * height];
    for (var y = 0; y < height; y++)
    {
        for (var x = 0; x < width; x++)
        {
            var o = y * stride + x * 4;
            source[o] = (byte)(x + 1);
            source[o + 1] = (byte)(y + 10);
            source[o + 2] = 100;
            source[o + 3] = 200;
        }
    }

    var packed = new byte[width * height * 3];
    Check(PixelPacker.TryPackBgr24(source, stride, width, height, packed), "打包参数合法");
    Check(packed[0] == 1 && packed[1] == 10 && packed[2] == 100, "BGR 顺序正确且丢掉 alpha");
    Check(packed[width * 3] == 1 && packed[width * 3 + 1] == 11, "第二行按 stride 取，没把 padding 当像素");
    Check(!PixelPacker.TryPackBgr24(source, width * 4 - 4, width, height, packed), "stride 小于 width*4 被拒绝");
    Check(!PixelPacker.TryPackBgr24(source, stride, width, height, new byte[3]), "目标缓冲不足被拒绝");

    var bgra = new byte[width * height * 4];
    Check(PixelPacker.TryCopyBgra32(source, stride, width, height, bgra), "Bgra32 整块复制通过");
    Check(bgra[3] == 200 && bgra[stride - 8 + 3] == 200, "Bgra32 保留 alpha（padding 未被当成像素写出）");

    var red = new byte[4 * 4];
    for (var i = 0; i < 4; i++)
    {
        red[i * 4] = 0;
        red[i * 4 + 1] = 0;
        red[i * 4 + 2] = 255;
        red[i * 4 + 3] = 255;
    }

    var (blue, green, r) = PixelPacker.AverageBgr(red, 2, 2, 8, 4);
    Check(Math.Abs(r - 255) < 0.01 && green < 0.01 && blue < 0.01, "纯红帧的通道均值正确（r=255,b=g=0）");

    var currentOpts = new CaptureOptions { TargetFps = 30, Mode = CaptureMode.Wgc };
    Check(CaptureConfig.TryApply(new System.Text.Json.Nodes.JsonObject { ["outputFormat"] = "bgr24" }, currentOpts, out var nextFormat, out _)
          && nextFormat.OutputFormat == PixelFormat.Bgr24, "outputFormat 补丁生效");
    Check(!CaptureConfig.TryApply(new System.Text.Json.Nodes.JsonObject { ["outputFormat"] = "gray8" }, currentOpts, out _, out var errFormat)
          && errFormat.StartsWith("outputFormat-invalid", StringComparison.Ordinal), "gray8 输出被拒绝");
    Check(CaptureConfig.TryApply(new System.Text.Json.Nodes.JsonObject { ["framePoolSize"] = 3 }, currentOpts, out var nextPool, out _)
          && nextPool.FramePoolSize == 3, "framePoolSize 补丁生效");
    Check(!CaptureConfig.TryApply(new System.Text.Json.Nodes.JsonObject { ["framePoolSize"] = 9 }, currentOpts, out _, out var errPool)
          && errPool == "framePoolSize-out-of-range", "framePoolSize 越界被拒绝");
}

Console.WriteLine("14) 按键台账（崩溃安全）");
{
    var dir = Path.Combine(Path.GetTempPath(), $"xingyuan-held-{Guid.NewGuid():N}");
    var path = Path.Combine(dir, "held-keys.json");

    Check(XingYuan.Core.Input.HeldKeyStore.ReadStale(path).Keys.Length == 0, "文件不存在时读回为空");

    using (var store = new XingYuan.Core.Input.HeldKeyStore(path))
    {
        store.TrackKey(0x57); // W
        store.TrackKey(0x41); // A
        store.TrackButton((int)InputButton.Left);
        Check(store.HeldKeyCount == 2 && store.HeldButtonCount == 1, "台账内计数正确");

        store.Flush();
        var stale = XingYuan.Core.Input.HeldKeyStore.ReadStale(path);
        Check(stale.Keys.Contains(0x57) && stale.Keys.Contains(0x41), "已按下的键落盘可读回");
        Check(stale.Buttons.Contains((int)InputButton.Left), "已按下的鼠标键落盘可读回");

        store.UntrackKey(0x41);
        store.Clear();
        store.Flush();
        Check(XingYuan.Core.Input.HeldKeyStore.ReadStale(path).Keys.Length == 0, "Clear 后盘上为空");

        // 半截文件不能把下次启动搞崩
        File.WriteAllText(path, "{ broken");
        Check(XingYuan.Core.Input.HeldKeyStore.ReadStale(path).Keys.Length == 0, "坏 JSON 读回为空而不是抛异常");
    }

    // Worker 中被强杀时留下的台账，下次启动必须能读到（这是启动补抬的唯一输入）
    File.WriteAllText(path, "{\"Keys\":[87,65],\"Buttons\":[0]}");
    var leftover = XingYuan.Core.Input.HeldKeyStore.ReadStale(path);
    Check(leftover.Keys.Length == 2 && leftover.Buttons.Length == 1, "模拟强杀残留能被读到");

    try { Directory.Delete(dir, recursive: true); } catch { /* 清理失败无所谓 */ }
}

Console.WriteLine("15) 诊断包与遥测");
{
    var ring = new XingYuan.Core.Diagnostics.RingBuffer<int>(3);
    ring.Add(1);
    ring.Add(2);
    ring.Add(3);
    ring.Add(4);
    var snapshot = ring.Snapshot();
    Check(ring.Count == 3, $"环形缓冲不超容量（{ring.Count}）");
    Check(snapshot[0] == 2 && snapshot[1] == 3 && snapshot[2] == 4, "满了覆盖最旧且保持最旧→最新顺序");

    // BMP：3×3、每行 9 字节要补 3 字节 padding，总大小 = 54 + 12×3
    const int bw = 3, bh = 3;
    var bgr = new byte[bw * 3 * bh];
    for (var y = 0; y < bh; y++)
    {
        for (var x = 0; x < bw; x++)
        {
            var o = (y * bw + x) * 3;
            bgr[o] = (byte)(y + 1);      // B 通道当行号用
            bgr[o + 1] = (byte)(x + 1);  // G 通道当列号用
            bgr[o + 2] = 200;
        }
    }

    var bmp = XingYuan.Core.Diagnostics.BmpWriter.Encode(bgr, bw, bh, bw * 3, PixelFormat.Bgr24, 960);
    Check(bmp.Length == 54 + 12 * bh, $"BMP 大小含行对齐 padding（{bmp.Length}）");
    Check(bmp[0] == 'B' && bmp[1] == 'M', "BMP 魔数正确");
    Check(BitConverter.ToInt32(bmp, 18) == bw && BitConverter.ToInt32(bmp, 22) == bh, "BMP 宽高写入正确");
    Check(BitConverter.ToInt16(bmp, 28) == 24, "BMP 24 位");
    // 自底向上：文件里第一行像素必须是原图最后一行（y=2 → B=3）
    Check(bmp[54] == 3 && bmp[55] == 1, $"BMP 自底向上（首行 B={bmp[54]} G={bmp[55]}）");

    var wide = new byte[1600 * 3 * 1];
    var shrunk = XingYuan.Core.Diagnostics.BmpWriter.Encode(wide, 1600, 1, 1600 * 3, PixelFormat.Bgr24, 960);
    Check(BitConverter.ToInt32(shrunk, 18) == 800, $"超过 960 宽按 2 倍抽点缩小（{BitConverter.ToInt32(shrunk, 18)}）");

    Check(XingYuan.Core.Diagnostics.DiagnosticsBundle.Csv("a,b") == "\"a,b\"", "CSV 含逗号时加引号");
    Check(XingYuan.Core.Diagnostics.DiagnosticsBundle.Csv("plain") == "plain", "CSV 普通值不加引号");
    Check(XingYuan.Core.Diagnostics.DiagnosticsBundle.Csv("say \"hi\"") == "\"say \"\"hi\"\"\"", "CSV 内部引号被转义");

    // 日志尾部：从中间截断时首行是半行，必须丢掉并留标记
    var logDir = Path.Combine(Path.GetTempPath(), $"xingyuan-diag-{Guid.NewGuid():N}");
    Directory.CreateDirectory(logDir);
    var logFile = Path.Combine(logDir, "worker-test.log");
    File.WriteAllLines(logFile, Enumerable.Range(0, 200).Select(i => $"line-{i:000}-XXXXXXXX"));
    var tail = XingYuan.Core.Diagnostics.DiagnosticsBundle.ReadLogTail(logFile, 400);
    Check(tail is not null && tail.Contains("line-199"), "日志尾部包含最后一行");
    Check(tail!.StartsWith("...", StringComparison.Ordinal), "截断时留下明确标记");

    using var log = new XingYuan.Core.Logging.AgentLog(Path.Combine(logDir, "logs"), "diagtest", toConsole: false);
    log.Info("诊断自测日志一行");

    var collector = new XingYuan.Core.Diagnostics.DiagnosticsCollector();
    for (var i = 0; i < 3; i++)
    {
        collector.AddFrame(new XingYuan.Core.Diagnostics.FrameSample(i + 10, Clock.NowTicks(), DateTimeOffset.Now, 12.5, new RectI(0, 0, 1280, 720), PixelFormat.Bgr24, 3.1, 1.9, 1.2, 100 + i, 0));
    }

    collector.AddStep(new XingYuan.Core.Diagnostics.StepSample(Clock.NowTicks(), DateTimeOffset.Now, 11, "run-1", "step.a", TaskRunStatus.Succeeded, "ok", 42.0));
    collector.AddStep(new XingYuan.Core.Diagnostics.StepSample(Clock.NowTicks(), DateTimeOffset.Now, 12, "run-1", "step.b", TaskRunStatus.Failed, "boom", 7.5));

    var bundle = XingYuan.Core.Diagnostics.DiagnosticsBundle.Create(new XingYuan.Core.Diagnostics.DiagnosticsRequest
    {
        OutputDirectory = Path.Combine(logDir, "diagnostics"),
        WorkerVersion = "test",
        Collector = collector,
        State = new System.Text.Json.Nodes.JsonObject { ["state"] = "running", ["fps"] = 30.0 },
        Log = log,
        RecordingsDirectory = null,
        Note = "unit",
        FrameImage = bmp,
        FrameSequence = 12,
        RecordingMetaLimit = 0,
    });

    Check(File.Exists(bundle.Path), $"诊断包已生成（{Path.GetFileName(bundle.Path)}）");
    Check(bundle.Bytes > 1000, $"包非空（{bundle.Bytes} 字节）");
    Check(bundle.Names.Contains("manifest.json") && bundle.Names.Contains("state.json"), "含 manifest 与 state");
    Check(bundle.Names.Contains("metrics/frames.csv") && bundle.Names.Contains("metrics/steps.csv"), "含帧与步骤时间线");
    Check(bundle.Names.Any(n => n.StartsWith("frame/latest-12", StringComparison.Ordinal)), "含缩略图且文件名带帧号");
    Check(bundle.Names.Contains("logs/recent.log"), "含内存环日志");

    using (var zip = System.IO.Compression.ZipFile.OpenRead(bundle.Path))
    {
        var framesCsv = new StreamReader(zip.GetEntry("metrics/frames.csv")!.Open()).ReadToEnd();
        var stepsCsv = new StreamReader(zip.GetEntry("metrics/steps.csv")!.Open()).ReadToEnd();
        var manifestText = new StreamReader(zip.GetEntry("manifest.json")!.Open()).ReadToEnd();
        var framesRows = framesCsv.Trim().Split('\n').Length;
        var stepsRows = stepsCsv.Trim().Split('\n').Length;
        Check(framesRows == 4, $"帧时间线 = 表头 + 3 行（{framesRows}）");
        Check(stepsRows == 3, $"步骤时间线 = 表头 + 2 行（{stepsRows}）");
        Check(framesCsv.Contains(",0,0,1280,720,Bgr24,"), "帧行内含几何(x,y,w,h)与格式");
        Check(framesCsv.Split('\n')[1].Contains(":"), "帧行带墙钟时间，可与日志对齐");
        Check(stepsCsv.Contains("boom"), "失败的步骤带上了失败原因");
        Check(stepsCsv.Split('\n')[0].StartsWith("wall,atMs,frameSeq,", StringComparison.Ordinal), "步骤表首三列是墙钟/单调/帧号");
        Check(stepsCsv.Split('\n')[2].Split(',')[2] == "12", "失败步骤带着当时的帧号（12）");
        Check(manifestText.Contains("\"includesFrameImage\": true"), "manifest 声明含缩略图");

        // 帧号必须能和 state.json 对上：这是"定位到帧号"的可判定形式
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(manifestText)!.AsObject();
        Check(manifest["frameSamples"]!.GetValue<int>() == 3, "manifest 记了帧样本数");
        Check(manifest["entries"]!.AsArray().Count == bundle.Names.Count, "manifest 条目清单与实际条目数一致");
        Check(manifest["includesDisplayMetrics"]!.GetValue<bool>() == false, "没给显示器明细时 manifest 说没有");
        Check(manifest["includesLibraryReport"]!.GetValue<bool>() == false, "没给库校验时 manifest 说没有");
    }

    // 不带图的导出：必须没有 frame/ 条目，且 manifest 显式说没有
    var noFrame = XingYuan.Core.Diagnostics.DiagnosticsBundle.Create(new XingYuan.Core.Diagnostics.DiagnosticsRequest
    {
        OutputDirectory = Path.Combine(logDir, "diagnostics"),
        WorkerVersion = "test",
        Collector = collector,
        State = new System.Text.Json.Nodes.JsonObject { ["state"] = "idle" },
        Log = log,
        Note = new string('x', 400), // 超长备注：必须截断并标记
        FrameImage = null,
        RecordingMetaLimit = 0,
    });
    Check(noFrame.Names.All(n => !n.StartsWith("frame/", StringComparison.Ordinal)), "includeFrame=false 时不打缩略图");
    Check(noFrame.Path.EndsWith(".zip", StringComparison.Ordinal) && noFrame.Path != bundle.Path, "连续两次导出生成不同文件（毫秒级命名）");
    using (var zip = System.IO.Compression.ZipFile.OpenRead(noFrame.Path))
    {
        var m = System.Text.Json.Nodes.JsonNode.Parse(new StreamReader(zip.GetEntry("manifest.json")!.Open()).ReadToEnd())!.AsObject();
        Check(m["includesFrameImage"]!.GetValue<bool>() == false, "manifest 标明没有缩略图");
        Check(m["note"]!.GetValue<string>().Length == 200 && m["noteTruncated"]!.GetValue<bool>(), "超长 note 被截断到 200 并标记");
    }

    // 显示器/DPI 明细与地图库校验：两段都可选，给了就进包、manifest 要说"有"；没给要说"没有"
    var displayNode = new System.Text.Json.Nodes.JsonObject
    {
        ["dpiAwareness"] = "按显示器感知 v2",
        ["monitorCount"] = 1,
        ["monitors"] = new System.Text.Json.Nodes.JsonArray(
            new System.Text.Json.Nodes.JsonObject { ["index"] = 0, ["scalePercent"] = 150 }),
    };
    var libraryNode = new System.Text.Json.Nodes.JsonObject
    {
        ["kind"] = "map-packages",
        ["checked"] = true,
        ["issueCount"] = 0,
        ["summary"] = "清单与 1 个产物一致，没有缺失或改动",
    };
    var enriched = XingYuan.Core.Diagnostics.DiagnosticsBundle.Create(new XingYuan.Core.Diagnostics.DiagnosticsRequest
    {
        OutputDirectory = Path.Combine(logDir, "diagnostics"),
        WorkerVersion = "test",
        Collector = collector,
        State = new System.Text.Json.Nodes.JsonObject { ["state"] = "idle" },
        Log = log,
        FrameImage = null,
        RecordingMetaLimit = 0,
        Display = displayNode,
        Library = libraryNode,
    });
    Check(enriched.Names.Contains("metrics/display.json"), "带显示器明细时包里出现 metrics/display.json");
    Check(enriched.Names.Contains("metrics/library.json"), "带库校验时包里出现 metrics/library.json");
    using (var zip = System.IO.Compression.ZipFile.OpenRead(enriched.Path))
    {
        var displayText = new StreamReader(zip.GetEntry("metrics/display.json")!.Open()).ReadToEnd();
        var libraryText = new StreamReader(zip.GetEntry("metrics/library.json")!.Open()).ReadToEnd();
        var manifestText = new StreamReader(zip.GetEntry("manifest.json")!.Open()).ReadToEnd();
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(manifestText)!.AsObject();
        // 包里是标准 JSON，中文会被转义成 \uXXXX，所以按"解析后取值"验，别按字面找中文
        var displayJson = System.Text.Json.Nodes.JsonNode.Parse(displayText)!.AsObject();
        var libraryJson = System.Text.Json.Nodes.JsonNode.Parse(libraryText)!.AsObject();
        Check(displayJson["monitors"]!.AsArray()[0]!["scalePercent"]!.GetValue<int>() == 150 &&
              displayJson["dpiAwareness"]!.GetValue<string>() == "按显示器感知 v2",
            "显示器段保留了缩放百分比与感知模式");
        Check(libraryJson["checked"]!.GetValue<bool>() && libraryJson["issueCount"]!.GetValue<int>() == 0 &&
              libraryJson["summary"]!.GetValue<string>().Length > 0,
            "库校验段保留了结论（结论在 summary，中文已转义）");
        Check(manifest["includesDisplayMetrics"]!.GetValue<bool>(), "manifest 标明含显示器明细");
        Check(manifest["includesLibraryReport"]!.GetValue<bool>(), "manifest 标明含库校验结论");
    }

    // 地图根目录解析：App 界面与诊断包必须用同一套规则，否则包里核的不是界面在读的那份
    var rootsBase = Path.Combine(logDir, "roots");
    var defaultRoot = XingYuan.Core.Maps.MapRoots.Default(rootsBase);
    Check(defaultRoot == Path.Combine(rootsBase, "data", "map"), "默认地图根是 data/map");
    Directory.CreateDirectory(defaultRoot);
    Check(XingYuan.Core.Maps.MapRoots.Resolve(rootsBase) == defaultRoot, "没有 import 清单时用随包目录");
    Directory.CreateDirectory(Path.Combine(defaultRoot, "import"));
    File.WriteAllText(Path.Combine(defaultRoot, "import", XingYuan.Core.Maps.MapImporter.ManifestFileName), "{}");
    Check(XingYuan.Core.Maps.MapRoots.Resolve(rootsBase) == Path.Combine(defaultRoot, "import"),
        "import 里有清单时优先读 import");

    // 正式包只有 worker/data/map 这一份：App 根目录下没有 data/map 时也必须解析到它
    var publishBase = Path.Combine(logDir, "publish");
    var publishMap = Path.Combine(publishBase, "worker", "data", "map");
    Directory.CreateDirectory(Path.Combine(publishMap, "import"));
    File.WriteAllText(Path.Combine(publishMap, "import", XingYuan.Core.Maps.MapImporter.ManifestFileName), "{}");
    Check(XingYuan.Core.Maps.MapRoots.Resolve(publishBase) == Path.Combine(publishMap, "import"),
        "发布布局解析到 worker/data/map（仍优先 import 清单）");
    File.Delete(Path.Combine(publishMap, "import", XingYuan.Core.Maps.MapImporter.ManifestFileName));
    Check(XingYuan.Core.Maps.MapRoots.Resolve(publishBase) == publishMap,
        "发布布局没有 import 清单时用 worker/data/map");

    // 新布局：界面在发布根的 app\ 里，兄弟目录 worker\ / updater\ 才是安装根；路径全部相对程序目录算，不认机器绝对路径
    var appBase = Path.Combine(publishBase, XingYuan.Core.Hosting.InstallLayout.AppFolderName);
    Directory.CreateDirectory(appBase);
    Directory.CreateDirectory(Path.Combine(publishBase, "worker"));
    File.WriteAllText(Path.Combine(publishBase, "worker", "XingYuan.Worker.exe"), string.Empty);
    Directory.CreateDirectory(Path.Combine(publishBase, "updater"));
    Check(XingYuan.Core.Hosting.InstallLayout.Root(appBase) == publishBase,
        "界面在 app 子目录时安装根是上一级");
    Check(XingYuan.Core.Hosting.InstallLayout.Root(publishBase) == publishBase,
        "发布根本身的安装根就是自己");
    var devBase = Path.Combine(logDir, "dev");
    Check(XingYuan.Core.Hosting.InstallLayout.Root(devBase) == devBase,
        "开发态没有兄弟目录时安装根就是程序目录");
    Check(XingYuan.Core.Hosting.InstallLayout.WorkerCandidates(appBase)[0] ==
          Path.Combine(publishBase, "worker", "XingYuan.Worker.exe"),
        "界面首选发布根 worker 目录里的服务");
    Check(XingYuan.Core.Maps.MapRoots.Resolve(appBase) == publishMap,
        "界面在 app 子目录时地图根仍是发布根的 worker/data/map");

    try { Directory.Delete(logDir, recursive: true); } catch { /* 清理失败无所谓 */ }
}

Console.WriteLine("16) 场景识别（锚点 + 迟滞 + 健康检查）");
{
    // 合成帧：每个场景一组“硬边方块波”，周期与相位都不同。
    // 之所以不用平滑正弦：锚点特征已经改成格尺度梯度（|dx|+|dy|），
    // 正弦的梯度幅度只跟斜率有关，不同场景振幅相同就会撞在一起；
    // 硬边条纹的梯度集中在边沿，周期/相位不同 → 梯度网格天然可分。
    // 也不用随机噪声：缩放测试要求 1280→1920 重采样后仍能对上，噪声会整体失配。
    byte Pattern(int scene, int x, int y)
    {
        var px = scene == 99 ? 47 : 96 + scene * 18;
        var py = scene == 99 ? 33 : 72 + scene * 14;
        var phase = scene * 7;
        return ((x + phase) / px + (y + phase) / py) % 2 == 0 ? (byte)200 : (byte)40;
    }

    var pool = new FramePool(3);
    var seqCounter = 0;

    FrameLease MakeFrame(int scene, int width = 1920, int height = 1080, PixelFormat format = PixelFormat.Bgr24, Action<byte[]>? fill = null)
    {
        var bpp = format switch { PixelFormat.Bgra32 => 4, PixelFormat.Gray8 => 1, _ => 3 };
        var stride = width * bpp;
        var buffer = pool.Rent(stride * height)!;
        var pixels = buffer.Pixels;
        if (fill is not null)
        {
            fill(pixels);
        }
        else
        {
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var v = Pattern(scene, x * 1920 / width, y * 1080 / height);
                    var o = y * stride + x * bpp;
                    pixels[o] = v;
                    if (bpp > 1) pixels[o + 1] = v;
                    if (bpp > 2) pixels[o + 2] = v;
                    if (bpp > 3) pixels[o + 3] = 255;
                }
            }
        }

        pool.Publish(buffer, new FrameMeta(++seqCounter, Clock.NowTicks(), new RectI(0, 0, width, height), width, height, stride, format));
        pool.TryGetLatest(out var lease);
        return lease;
    }

    var scenes = new[] { SceneId.Login, SceneId.MainMenu, SceneId.World, SceneId.Map, SceneId.Dialog, SceneId.Combat, SceneId.Home };
    var anchorRects = new[] { new RectI(24, 24, 260, 160), new RectI(600, 900, 320, 140) };

    // 1. 从合成帧里采锚点，每个场景两块
    var set = new SceneAnchorSet();
    foreach (var scene in scenes)
    {
        using var lease = MakeFrame((int)scene);
        for (var i = 0; i < anchorRects.Length; i++)
        {
            var gray = SceneAnchorSet.SampleGrid(lease.Buffer, anchorRects[i]);
            set.Add(scene, new SceneAnchor($"{scene}-{i}", anchorRects[i], gray), 0.72);
        }
    }

    Check(set.Scenes.Count() == scenes.Length, $"锚点覆盖 {scenes.Length} 个场景（{set.Scenes.Count()}）");
    Check(set.AnchorsOf(SceneId.World).Count == 2, "一个场景可以挂多个锚点");

    var classifier = new SceneClassifier(set);

    // 2. 同场景必须 100% 判对，且得分接近 1
    var miss = 0;
    foreach (var scene in scenes)
    {
        using var lease = MakeFrame((int)scene);
        var match = classifier.Classify(lease.Buffer);
        if (match.Scene != scene || match.Score < 0.95) miss++;
        if (match.Scene != scene)
        {
            Console.WriteLine($"  {scene} → {match.Scene} score={match.Score:F3}");
        }
    }
    Check(miss == 0, $"合成帧全部判对（错 {miss} 个）");

    // 3. 完全无关的画面必须判 Unknown，不能被阈值放过
    {
        using var lease = MakeFrame(99);
        var match = classifier.Classify(lease.Buffer);
        Check(match.Scene == SceneId.Unknown, $"无关画面判 Unknown（{match.Scene} score={match.Score:F3}）");
    }

    // 4. 分辨率无关：同样的图案在 1280×720 上按参考系等比采样，仍应认出 World
    {
        using var lease = MakeFrame((int)SceneId.World, 1280, 720);
        var match = classifier.Classify(lease.Buffer);
        Check(match.Scene == SceneId.World && match.Score > 0.72, $"1280×720 缩放后仍识别（{match.Scene} {match.Score:F3}）");
    }

    // 5. BGRA32 与 Gray8 也要能算（真机有 bgra32 输出，诊断缩略图是 gray8）
    foreach (var format in new[] { PixelFormat.Bgra32, PixelFormat.Gray8 })
    {
        using var lease = MakeFrame((int)SceneId.Combat, 1920, 1080, format);
        var match = classifier.Classify(lease.Buffer);
        Check(match.Scene == SceneId.Combat, $"{format} 帧可识别（{match.Scene} {match.Score:F3}）");
    }

    // 6. 健康检查：黑屏与纯色必须判 Loading，且不进入模板匹配
    {
        using var black = MakeFrame(0, 1920, 1080, PixelFormat.Bgr24, pixels => Array.Clear(pixels));
        Check(!SceneHealth.IsUsable(black.Buffer, out var r1) && r1 == "frame-black", $"黑屏判不可用（{r1}）");
        var tracker = new SceneTracker(classifier);
        using var ctx = new FrameContext(black);
        var obs = tracker.Observe(ctx);
        Check(obs.Scene == SceneId.Loading, $"黑屏直接判 Loading（{obs.Scene}）");
    }
    {
        using var plain = MakeFrame(0, 1920, 1080, PixelFormat.Bgr24, pixels =>
        {
            for (var i = 0; i < pixels.Length; i++) pixels[i] = 128;
        });
        Check(!SceneHealth.IsUsable(plain.Buffer, out var r2) && r2 == "frame-plain", $"纯色页判不可用（{r2}）");
    }
    {
        using var small = MakeFrame(0, 320, 180);
        Check(!SceneHealth.IsUsable(small.Buffer, out var r3) && r3.StartsWith("frame-too-small", StringComparison.Ordinal), $"过小帧判不可用（{r3}）");
    }

    // 7. 迟滞：单帧跳变不切，连续 2 帧才切；掉分 3 帧才退回 Unknown
    {
        var tracker = new SceneTracker(classifier, confirmFrames: 2, dropFrames: 3);

        using (var ctx = new FrameContext(MakeFrame((int)SceneId.World, 1920, 1080)))
        {
            var obs = tracker.Observe(ctx);
            Check(obs.Scene == SceneId.World, $"首帧直接采纳（{obs.Scene}）");
        }

        using (var ctx = new FrameContext(MakeFrame((int)SceneId.Combat)))
        {
            var obs = tracker.Observe(ctx);
            Check(obs.Scene == SceneId.World && !obs.Stable, $"单帧跳变不切换（{obs.Scene} stable={obs.Stable}）");
        }

        using (var ctx = new FrameContext(MakeFrame((int)SceneId.Combat)))
        {
            var obs = tracker.Observe(ctx);
            Check(obs.Scene == SceneId.Combat && obs.Stable, $"连续 2 帧确认切换（{obs.Scene}）");
            Check(obs.ChangedAtSequence == ctx.Sequence, "切换时记录发生帧号");
        }

        // 中间夹一帧 World 属于干扰，计数必须重新从 1 开始
        using (var ctx = new FrameContext(MakeFrame(99)))
        {
            _ = tracker.Observe(ctx);
        }
        using (var ctx = new FrameContext(MakeFrame((int)SceneId.World)))
        {
            var obs = tracker.Observe(ctx);
            Check(obs.Scene == SceneId.Combat && !obs.Stable, $"从未知帧回来后先进入确认期（{obs.Scene}）");
        }
        using (var ctx = new FrameContext(MakeFrame((int)SceneId.World)))
        {
            var obs = tracker.Observe(ctx);
            Check(obs.Scene == SceneId.World && obs.Stable, $"再确认一帧后切到 World（{obs.Scene}）");
        }
    }

    // 8. 连续 3 帧无锚点命中才退回 Unknown（避免一次动画抖动就清空状态）
    {
        var tracker = new SceneTracker(classifier, confirmFrames: 1, dropFrames: 3);
        using (var ctx = new FrameContext(MakeFrame((int)SceneId.Map)))
        {
            _ = tracker.Observe(ctx);
        }

        var scenes2 = new List<SceneId>();
        for (var i = 0; i < 3; i++)
        {
            using var ctx = new FrameContext(MakeFrame(99));
            scenes2.Add(tracker.Observe(ctx).Scene);
        }
        Check(scenes2[0] == SceneId.Map && scenes2[1] == SceneId.Map, $"掉分 1–2 帧仍保持 Map（{string.Join(",", scenes2)}）");
        Check(scenes2[2] == SceneId.Unknown, $"掉分 3 帧退回 Unknown（{scenes2[2]}）");
    }

    // 9. 锚点集的 JSON 往返：写出去再读回来，结论必须一致
    {
        var json = set.ToJson();
        var round = SceneAnchorSet.Parse(json);
        using var lease = MakeFrame((int)SceneId.Home);
        var match = new SceneClassifier(round).Classify(lease.Buffer);
        Check(match.Scene == SceneId.Home, $"锚点集 JSON 往返后仍识别（{match.Scene} {match.Score:F3}）");
        Check(round.Scenes.Count() == set.Scenes.Count(), "往返后场景数不变");
        Check(Convert.FromBase64String(System.Text.Json.Nodes.JsonNode.Parse(json)!["scenes"]![0]!["anchors"]![0]!["gray"]!.GetValue<string>()).Length == SceneAnchorSet.GridWidth * SceneAnchorSet.GridHeight,
            "灰度补丁尺寸是 32×18");
    }

    // 10. 性能：9 个场景×2 锚点在 1080p 上必须远低于 5ms 预算
    {
        using var lease = MakeFrame((int)SceneId.World);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        const int rounds = 50;
        for (var i = 0; i < rounds; i++) _ = classifier.Classify(lease.Buffer);
        sw.Stop();
        var per = sw.Elapsed.TotalMilliseconds / rounds;
        Console.WriteLine($"  单帧识别 {per:F2}ms（{scenes.Length} 场景×2 锚点，1080p）");
        Check(per < 5.0, $"单帧识别低于 5ms 预算（{per:F2}ms）");
    }
}

Console.WriteLine("11) 输入后端还原：谁装谁拆，不看租约");
{
    var real = new FakeInputBackend(() => 0);
    var installed = new FakeInputBackend(() => 0);
    var other = new FakeInputBackend(() => 0);
    using var arbiter = new InputArbiter(real);

    Check(arbiter.TryReplaceBackend(installed, out var previous) && ReferenceEquals(previous, real), "装上要还原的后端");
    Check(arbiter.TryRestoreBackend(installed, real) && ReferenceEquals(arbiter.Backend, real), "没有租约时还原成功");

    Check(arbiter.TryReplaceBackend(installed, out _), "再次装上要还原的后端");
    var lease = arbiter.Acquire("输入后端还原", TimeSpan.FromMilliseconds(100));
    Check(lease is not null && ReferenceEquals(lease.Backend, installed), "租约绑在装上的那个后端");
    Check(arbiter.TryRestoreBackend(installed, real), "有租约时还原也成功（不征求租约同意）");
    Check(ReferenceEquals(lease!.Backend, installed), "旧租约仍用它拿到的那个对象");
    lease.Dispose();

    Check(!arbiter.TryRestoreBackend(other, real), "installed 不是当前后端时拒绝");
    Check(ReferenceEquals(arbiter.Backend, real), "拒绝时不改动当前后端");
}

{
    // 录制装饰器在 writer 关闭后仍要原样转发：关掉之后 AppendAction 静默返回，绝不能抛。
    var inner = new FakeInputBackend(() => 0);
    var dir = Path.Combine(Path.GetTempPath(), "xy-inputbackend-" + Guid.NewGuid().ToString("N")[..8]);
    var writer = RecordingWriter.Create(dir, "t",
        new FrameMeta(0, Clock.NowTicks(), new RectI(0, 0, 8, 8), 8, 8, 8 * 3, PixelFormat.Bgr24));
    var decorated = new RecordingInputBackend(inner, writer, () => 0);
    writer.Close();

    var threw = false;
    try
    {
        decorated.KeyDown(Keys.W);
        decorated.MouseMove(4, 5);
        decorated.ReleaseAll();
    }
    catch
    {
        threw = true;
    }

    Check(!threw && inner.Actions.Count == 3, $"录制关闭后装饰器仍转发且不抛（转发 {inner.Actions.Count} 条）");
    try { Directory.Delete(dir, recursive: true); } catch { /* 清理失败无所谓 */ }
}

Console.WriteLine("17) 观察会话 / 中断闸门 / 采集几何硬校验（1-2）");
await SceneGateAssertions.RunAsync(Check);
ResumeAssertions.Run(Check);
Console.WriteLine("19) 自动拾取与交互确认（1-4）");
PickupAssertions.Run(Check);
PickupScrollAssertions.Run(Check);
Console.WriteLine("20) 剧情跳过与选项确认（1-5）");
DialogAssertions.Run(Check);
Console.WriteLine("21) 静止画面确认心跳（M2 收口）");
FrameConfirmAssertions.Run(Check);
Console.WriteLine("22) 运行台账双实现 JSONL / SQLite（1-9）");
RunStoreAssertions.Run(Check);
Console.WriteLine("23) 数据目录隔离（1-10 --data）");
DataIsolationAssertions.Run(Check);
Console.WriteLine("24) 诊断时间线改查库（1-10）");
TimelineAssertions.Run(Check);
Console.WriteLine("25) 库体量治理（1-11）");
StoreMaintenanceAssertions.Run(Check);
Console.WriteLine("26) 地图数据管线（2-1）");
MapAssertions.Run(Check);
// 2-3：路线执行器（纯位置/朝向/时刻推演）
Console.WriteLine("27) 导航网格光栅化（2-2）");
NavRasterAssertions.Run(Check);
Console.WriteLine("28) 路线执行器（2-3）");
RouteAssertions.Run(Check);
// 2-4 / 2-8：分段录制与扫图覆盖率（都是纯数据断言，不依赖游戏窗口）
Console.WriteLine("29) 分段录制（2-4）");
SegmentAssertions.Run(Check);
Console.WriteLine("30) 扫图覆盖率（2-8）");
CoverageAssertions.Run(Check);
// 2-5 / 2-6 / 2-7：覆盖层投影、采集流程、战斗决策表（都是离线断言）
Console.WriteLine("31) 屏幕指引覆盖层（2-5）");
ProjectionAssertions.Run(Check);
Console.WriteLine("32) 采集/挖矿/砍树（2-6）");
GatherAssertions.Run(Check);
Console.WriteLine("33) 大世界战斗模板（2-7）");
CombatAssertions.Run(Check);
Console.WriteLine("34) 小地图定位器（1-8）");
LocatorAssertions.Run(Check);
Console.WriteLine("35) 传送全流程（1-7）");
TeleportAssertions.Run(Check);
Console.WriteLine("36) 地图浏览与瓦片底图（C1）");
MapConvertAssertions.Run(Check);
Console.WriteLine("37) 追踪（C2）");
MapTrackAssertions.Run(Check);
Console.WriteLine("38) 自定义路线（C3）");
MapRouteAssertions.Run(Check);
Console.WriteLine("39) 徽标解法（C4）");
MapSolveAssertions.Run(Check);
Console.WriteLine("40) 分发与桌面体验（C5）");
UpdateAssertions.Run(Check);
Console.WriteLine("41) 竖向分层（E 批）");
MapVerticalAssertions.Run(Check);
Console.WriteLine("42) 发行输入清单与发布布局地图");
MapReleaseAssertions.Run(Check);
Console.WriteLine("43) 独立更新器（P1-08）");
UpdateRunnerAssertions.Run(Check);
Console.WriteLine("44) 登录 / 领奖 / 邮件 / 商城（1-6）");
DailyAssertions.Run(Check);
Console.WriteLine("45) 登录/领奖加固（评审 2026-12-12）");
DailyGuardAssertions.Run(Check);

Console.WriteLine("46) 窗口消息路由（壳层：只有 WM_GETMINMAXINFO 进最大化约束）");
ShellRoutingAssertions.Run(Check);

Console.WriteLine();
if (failures.Count == 0)
{
    Console.WriteLine("ALL PASSED");
    return 0;
}

Console.WriteLine($"{failures.Count} 项失败：{string.Join(" / ", failures)}");
return 1;

// ── 测试替身 ──

/// <summary>
/// 引导集回放：把离线导出的 Gray8 裸帧塞进真实分类器，输出每类准确率与错判样例。
/// 这是“锚点选得对不对”的唯一客观证据；合成帧断言只证明算法链路没坏。
/// </summary>
static int EvalScenes(string grayDir, string anchorsPath, bool verbose = false){
    // 同 BenchScenes：阈值越界属于数据坏了，要一句话说清而不是抛堆栈。
    SceneAnchorSet set;
    try { set = SceneAnchorSet.Load(anchorsPath); }
    catch (Exception ex) { Console.WriteLine($"锚点集加载失败（{anchorsPath}）：{ex.Message}"); return 2; }
    var classifier = new SceneClassifier(set);
    var expected = new Dictionary<string, SceneId>
    {
        ["login"] = SceneId.Login,
        ["world"] = SceneId.World,
        ["map"] = SceneId.Map,
        ["shop"] = SceneId.MainMenu,
        ["loading"] = SceneId.Loading,
        ["combat"] = SceneId.Combat,
        ["home"] = SceneId.Home,
        ["dialog"] = SceneId.Dialog,
    };

    var pool = new FramePool(2);
    var perLabel = new Dictionary<string, (int Ok, int Total)>();
    var total = 0;
    var hits = 0;

    foreach (var file in Directory.GetFiles(grayDir, "*.gray").OrderBy(f => f))
    {
        var label = Path.GetFileName(file).Split("__")[0];
        if (!expected.TryGetValue(label, out var want)) continue;

        using var fs = File.OpenRead(file);
        var header = new byte[8];
        fs.ReadExactly(header);
        var width = BitConverter.ToInt32(header, 0);
        var height = BitConverter.ToInt32(header, 4);
        var raw = new byte[width * height];
        fs.ReadExactly(raw);

        var buffer = pool.Rent(raw.Length)!;
        Buffer.BlockCopy(raw, 0, buffer.Pixels, 0, raw.Length);
        pool.Publish(buffer, new FrameMeta(1, Clock.NowTicks(), new RectI(0, 0, width, height), width, height, width, PixelFormat.Gray8));
        pool.TryGetLatest(out var lease);

        SceneId got;
        if (!SceneHealth.IsUsable(lease.Buffer, out _)) got = SceneId.Loading;
        else got = classifier.Classify(lease.Buffer).Scene;

        if (verbose)
        {
            // 逐帧打印每个场景的最高分与对应锚点名：调锚点矩形时唯一看得见的东西。
            var parts = new List<string>();
            foreach (var scene in set.Scenes)
            {
                foreach (var a in set.AnchorsOf(scene))
                {
                    var s = set.Score(lease.Buffer, a);
                    parts.Add($"{scene}.{a.Name}={s:F2}");
                }
            }

            Console.WriteLine($"  score {label}/{Path.GetFileNameWithoutExtension(file)}: " + string.Join("  ", parts));        }

        lease.Dispose();

        var acc = perLabel.GetValueOrDefault(label, (0, 0));
        perLabel[label] = (acc.Item1 + (got == want ? 1 : 0), acc.Item2 + 1);
        total++;
        if (got == want) hits++;
        else Console.WriteLine($"  miss {Path.GetFileName(file)}  期望 {want}  实得 {got}");
    }

    Console.WriteLine("---- 引导集回放 ----");
    foreach (var (label, acc) in perLabel.OrderBy(p => p.Key))
    {
        Console.WriteLine($"  {label,-8} {acc.Item1}/{acc.Item2}  {acc.Item1 * 100.0 / Math.Max(1, acc.Item2):F1}%");
    }

    var rate = total == 0 ? 0 : hits * 100.0 / total;
    Console.WriteLine($"  合计 {hits}/{total} = {rate:F1}%（门槛 85%）");
    return rate >= 85 ? 0 : 1;
}


/// <summary>
/// 识别热路径的分配与耗时测量。评审要看的是“每帧还分配多少字节”，
/// 光看毫秒看不出 GC 抖动，所以两个数字都打出来。
/// </summary>
static int BenchScenes(string grayDir, string anchorsPath, int iters = 2000)
{
    // 阈值越界会让场景识别整体跑偏，加载失败就当场说清楚并退出，别让它变成一堆看不懂的堆栈。
    SceneAnchorSet set;
    try { set = SceneAnchorSet.Load(anchorsPath); }
    catch (Exception ex) { Console.WriteLine($"锚点集加载失败（{anchorsPath}）：{ex.Message}"); return 2; }
    var classifier = new SceneClassifier(set);
    var file = Directory.GetFiles(grayDir, "*.gray").OrderBy(f => f).First();

    using var fs = File.OpenRead(file);
    var header = new byte[8];
    fs.ReadExactly(header);
    var width = BitConverter.ToInt32(header, 0);
    var height = BitConverter.ToInt32(header, 4);
    var raw = new byte[width * height];
    fs.ReadExactly(raw);

    var pool = new FramePool(2);
    var buffer = pool.Rent(raw.Length)!;
    Buffer.BlockCopy(raw, 0, buffer.Pixels, 0, raw.Length);
    pool.Publish(buffer, new FrameMeta(1, Clock.NowTicks(), new RectI(0, 0, width, height), width, height, width, PixelFormat.Gray8));
    pool.TryGetLatest(out var lease);

    var warmup = 50;
    for (var i = 0; i < warmup; i++) classifier.Classify(lease.Buffer);

    var gc0Before = GC.CollectionCount(0);
    var allocBefore = GC.GetTotalAllocatedBytes(precise: true);
    var watch = System.Diagnostics.Stopwatch.StartNew();
    for (var i = 0; i < iters; i++) classifier.Classify(lease.Buffer);
    watch.Stop();

    var allocAfter = GC.GetTotalAllocatedBytes(precise: true);
    var perFrameBytes = (allocAfter - allocBefore) / iters;
    lease.Dispose();

    Console.WriteLine($"---- 识别热路径 ----");
    Console.WriteLine($"  帧 {width}x{height}，{set.AnchorCount} 锚点，{iters} 次");
    Console.WriteLine($"  平均 {watch.Elapsed.TotalMilliseconds / iters:F3} ms/帧（30fps 预算 33.3ms）");
    Console.WriteLine($"  每帧分配 {perFrameBytes} B；期间 Gen0 GC {GC.CollectionCount(0) - gc0Before} 次");
    return perFrameBytes <= 2048 ? 0 : 1;
}


static async Task<int> RunClientAsync(string pipeName, string? scenario)
{
    using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
    await pipe.ConnectAsync(5000);
    Console.WriteLine($"connected to {pipeName}");

    using var cts = new CancellationTokenSource();
    var pending = new Dictionary<long, TaskCompletionSource<WireMessage>>();
    var gate = new object();
    long seq = 0;
    var failures = new List<string>();
    var lastHeartbeat = new System.Text.Json.Nodes.JsonObject();
    var workerPid = 0;

    var pump = Task.Run(async () =>
    {
        try
        {
            while (!cts.IsCancellationRequested)
            {
                var message = await PipeFraming.ReadAsync(pipe, cts.Token);
                if (message is null) break;

                switch (message.Kind)
                {
                    case Kinds.Reply:
                        TaskCompletionSource<WireMessage>? tcs = null;
                        lock (gate)
                        {
                            if (pending.Remove(message.RequestId, out var found)) tcs = found;
                        }

                        tcs?.TrySetResult(message);
                        break;

                    case Kinds.Heartbeat:
                        if (message.Data is System.Text.Json.Nodes.JsonObject hb) lastHeartbeat = hb;
                        break;

                    case Kinds.Hello:
                        if (message.Data is System.Text.Json.Nodes.JsonObject hello && hello["pid"] is { } pidNode)
                        {
                            workerPid = pidNode.GetValue<int>();
                        }

                        break;
                }

                if (scenario is null)
                {
                    Console.WriteLine($"{message.Kind,-10} req={message.RequestId,-3} method={message.Method,-12} err={message.Error} data={message.Data}");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"read ended: {ex.Message}");
        }
    });

    async Task<(long Id, Task<WireMessage> Reply)> Begin(string method, System.Text.Json.Nodes.JsonNode? data = null)
    {
        long id;
        var tcs = new TaskCompletionSource<WireMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate) { id = ++seq; pending[id] = tcs; }
        await PipeFraming.WriteAsync(pipe, WireMessage.Command(id, method, data));
        return (id, tcs.Task);
    }

    async Task<WireMessage?> Send(string method, System.Text.Json.Nodes.JsonNode? data = null, int timeoutMs = 5000)
    {
        var (_, reply) = await Begin(method, data);
        var winner = await Task.WhenAny(reply, Task.Delay(timeoutMs));
        return winner == reply ? await reply : null;
    }

    void Check(bool ok, string name) { Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {name}"); if (!ok) failures.Add(name); }
    double Num(System.Text.Json.Nodes.JsonNode? data, string key) => data?[key]?.GetValue<double>() ?? 0;
    int Int(System.Text.Json.Nodes.JsonNode? data, string key) => data?[key]?.GetValue<int>() ?? 0;
    string Text(System.Text.Json.Nodes.JsonNode? data, string key) => data?[key]?.ToString() ?? "";

    (double cpu, double wsMb, double privMb) SampleWorker(int pid, int ms)
    {
        if (pid == 0) return (0, 0, 0);
        using var proc = System.Diagnostics.Process.GetProcessById(pid);
        var cpu0 = proc.TotalProcessorTime;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Thread.Sleep(ms);
        proc.Refresh();
        var cpu1 = proc.TotalProcessorTime;
        var percent = (cpu1 - cpu0).TotalMilliseconds / sw.Elapsed.TotalMilliseconds * 100.0;
        return (percent, proc.WorkingSet64 / 1048576.0, proc.PrivateMemorySize64 / 1048576.0);
    }

    if (string.IsNullOrEmpty(scenario))
    {
        await Send(Methods.StartTask, new System.Text.Json.Nodes.JsonObject { ["taskId"] = "capture.smoke" });
        await Task.Delay(2500);
        await Send(Methods.QueryState);
        await Task.Delay(500);
        await Send(Methods.Stop);
        await Task.Delay(500);
    }
    else if (scenario == "config-pause")
    {
        // 0-2 完整版验收：热改帧率立即生效、Pause 后 fps 归零、Resume 能恢复。
        // 必须自带一个会持续重绘的窗口：不带 hwnd 时 Worker 会按进程名找不到游戏，
        // 进而回落到任意可见窗口——命中静态窗口时 WGC 只出 1 帧，fps 恒为 0，场景假红。
        using var window = new TestWindow(1280, 720);
        Console.WriteLine($"scenario: config-pause  test window=0x{window.Handle:X}");
        var start = await Send(Methods.StartTask, new System.Text.Json.Nodes.JsonObject
        {
            ["taskId"] = "capture.smoke",
            ["hwnd"] = $"0x{window.Handle:X}",
            ["captureMode"] = "Wgc",
            ["targetFps"] = 30,
        });
        Check(start?.Error is null, "启动任务");
        await Task.Delay(1500);

        var before = await Send(Methods.QueryState);
        var fpsBefore = before?.Data?["fps"]?.GetValue<double>() ?? 0;
        Check(fpsBefore > 0, $"采集在跑（fps={fpsBefore:F1}）");

        var config = await Send(Methods.SetConfig, new System.Text.Json.Nodes.JsonObject { ["targetFps"] = 10 });
        Check(config?.Error is null, "SetConfig 被接受");
        Check(config?.Data?["targetFps"]?.GetValue<int>() == 10, "回包确认 targetFps=10");

        await Task.Delay(2000);
        var afterConfig = await Send(Methods.QueryState);
        var fpsCapped = afterConfig?.Data?["fps"]?.GetValue<double>() ?? -1;
        var target = afterConfig?.Data?["targetFps"]?.GetValue<int>() ?? -1;
        Check(target == 10, "热更新后 targetFps=10 生效");
        Check(fpsCapped is > 0 and <= 13, $"帧率被压到 10 附近（fps={fpsCapped:F1}）");

        var badConfig = await Send(Methods.SetConfig, new System.Text.Json.Nodes.JsonObject { ["targetFps"] = 500 });
        Check(badConfig?.Error?.StartsWith("config-invalid", StringComparison.Ordinal) == true, "非法配置被拒绝");

        var pause = await Send(Methods.Pause);
        Check(pause?.Error is null, "Pause 被接受");
        await Task.Delay(1500);
        var paused = await Send(Methods.QueryState);
        Check(paused?.Data?["state"]?.GetValue<string>() == "paused", "状态为 paused");
        Check(paused?.Data?["paused"]?.GetValue<bool>() == true, "paused 标志为真");
        Check((paused?.Data?["fps"]?.GetValue<double>() ?? 1) == 0, "暂停后 fps=0");

        var resume = await Send(Methods.Resume);
        Check(resume?.Error is null, "Resume 被接受");
        await Task.Delay(2000);
        var resumed = await Send(Methods.QueryState);
        var fpsAfterResume = resumed?.Data?["fps"]?.GetValue<double>() ?? 0;
        Check(resumed?.Data?["paused"]?.GetValue<bool>() == false, "paused 标志已清除");
        // 任务（capture.smoke）到这里早已自己跑完，暂停只是把状态留在 paused。
        // 没有在跑的任务时 Resume 必须落回 idle：写成 running 就是“没有任务却在运行”，
        // 之后 StartTask 的 idle→starting 永远失败（界面计划第十节第一条）。
        // “有任务在跑时 Resume 仍回 running”由 pause-task 场景守着，两条分支各有一条断言。
        Check(Text(resumed?.Data, "runningTask").Length == 0, "确认此刻没有在跑的任务");
        Check(Text(resumed?.Data, "state") == "idle", $"无在跑任务时 Resume 落回 idle（{Text(resumed?.Data, "state")}）");
        Check(fpsAfterResume > 0, $"恢复后重新出帧（fps={fpsAfterResume:F1}）");

        await Send(Methods.Stop);
        await Task.Delay(500);
    }
    else if (scenario == "pause-task")
    {
        // 任务级暂停：长跑任务在节点边界停住，Resume 后继续并跑完。
        Console.WriteLine("scenario: pause-task");
        using var window = new TestWindow(1280, 720);
        var start = await Send(Methods.StartTask, new System.Text.Json.Nodes.JsonObject
        {
            ["taskId"] = "capture.longrun",
            ["hwnd"] = $"0x{window.Handle:X}",
            ["captureMode"] = "Wgc",
            ["targetFps"] = 30,
        });
        Check(start?.Error is null, "启动长跑任务");
        await Task.Delay(1200);

        var pause = await Send(Methods.Pause);
        Check(pause?.Error is null, "Pause 被接受");
        await Task.Delay(1500);

        var mid = await Send(Methods.QueryState);
        Check(mid?.Data?["state"]?.GetValue<string>() == "paused", "暂停中状态为 paused");
        Check(mid?.Data?["runningTask"]?.GetValue<string>() == "capture.longrun", "任务未结束（停在节点边界）");

        var resume = await Send(Methods.Resume);
        Check(resume?.Error is null, "Resume 被接受");
        await Task.Delay(4000);

        var done = await Send(Methods.QueryState);
        Check(done?.Data?["lastStatus"]?.GetValue<string>() == "Succeeded", "恢复后任务跑完");
        Check(done?.Data?["state"]?.GetValue<string>() == "idle", "任务结束后回到 idle");

        await Send(Methods.Stop);
        await Task.Delay(500);
    }

    else if (scenario == "pause-natural-end")
    {
        // 界面计划第十节第一条的回归：没有在跑的任务时 Resume 必须落回空闲，之后能再次启动。
        // 老毛病的前提是“状态停在 paused 但任务已经收工”——这有两种来法：
        //   a) 暂停期间任务自己收工（Pause 落在最后一个节点上）；
        //   b) 任务先跑完、之后才按 Pause（可观察到的状态与 a 完全相同）。
        // b 是确定性的，先按 b 断言；a 再试几次，命中就追加断言，没命中只记一行说明（不是失败）。
        Console.WriteLine("scenario: pause-natural-end");
        using var window = new TestWindow(1280, 720);
        System.Text.Json.Nodes.JsonObject Start(string taskId) => new()
        {
            ["taskId"] = taskId,
            ["hwnd"] = $"0x{window.Handle:X}",
            ["captureMode"] = "Wgc",
            ["targetFps"] = 30,
        };

        async Task<bool> WaitUntilAsync(Func<System.Text.Json.Nodes.JsonNode?, bool> until, int timeoutMs)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                var probe = await Send(Methods.QueryState, null, 5000);
                if (until(probe?.Data)) return true;
                await Task.Delay(100);
            }

            return false;
        }

        // b) 任务跑完 → Pause → 状态停在 paused 且没有在跑的任务。
        var first = await Send(Methods.StartTask, Start("capture.longrun"));
        Check(first?.Error is null, $"启动长跑任务（{first?.Error}）");
        var ended = await WaitUntilAsync(
            d => Text(d, "runningTask").Length == 0 && Text(d, "lastStatus") == "Succeeded", 15000);
        Check(ended, "任务已自己跑完");
        var pause = await Send(Methods.Pause);
        Check(pause?.Error is null, $"Pause 被接受（{pause?.Error}）");
        var paused = await Send(Methods.QueryState);
        Check(Text(paused?.Data, "state") == "paused", $"暂停后状态为 paused（{Text(paused?.Data, "state")}）");
        Check(Text(paused?.Data, "runningTask").Length == 0, "此刻没有在跑的任务");

        var resume = await Send(Methods.Resume);
        Check(resume?.Error is null, $"Resume 被接受（{resume?.Error}）");
        Check(Text(resume?.Data, "state") == "idle", $"Resume 后状态落回 idle（{Text(resume?.Data, "state")}）");
        var afterResume = await Send(Methods.QueryState);
        Check(Text(afterResume?.Data, "state") == "idle", $"QueryState 也是 idle（{Text(afterResume?.Data, "state")}）");

        var again = await Send(Methods.StartTask, Start("capture.smoke"));
        Check(again?.Error is null, $"能再次启动（{again?.Error}）");
        await Send(Methods.Stop);
        await Task.Delay(600);

        // a) 真正“暂停期间收工”：Pause 要落在最后一个节点那一拍（8 步 × 250ms ≈ 2s）。
        // 落早了任务停在节点边界不会结束，落晚了就是 b。逐个延时试，命中才断言。
        var hit = false;
        for (var delayMs = 1300; delayMs <= 2300 && !hit; delayMs += 100)
        {
            var start = await Send(Methods.StartTask, Start("capture.longrun"));
            if (start?.Error is not null)
            {
                await Send(Methods.Stop);
                await Task.Delay(500);
                continue;
            }

            await Task.Delay(delayMs);
            await Send(Methods.Pause);
            hit = await WaitUntilAsync(
                d => Text(d, "runningTask").Length == 0 && Text(d, "state") == "paused", 3000);
            if (!hit)
            {
                await Send(Methods.Stop);
                await Task.Delay(600);
            }
        }

        if (hit)
        {
            var resumeMid = await Send(Methods.Resume);
            Check(resumeMid?.Error is null, $"暂停中收工后 Resume 被接受（{resumeMid?.Error}）");
            Check(Text(resumeMid?.Data, "state") == "idle",
                $"暂停中收工后 Resume 落回 idle（{Text(resumeMid?.Data, "state")}）");
            var restart = await Send(Methods.StartTask, Start("capture.smoke"));
            Check(restart?.Error is null, $"暂停中收工后能再次启动（{restart?.Error}）");
        }
        else
        {
            Console.WriteLine("  note  本轮没撞上「暂停期间收工」那一拍（b 已覆盖同一状态契约，不判失败）");
        }

        await Send(Methods.Stop);
        await Task.Delay(500);
    }

    else if (scenario == "resume.realtime")
    {
        // 界面计划第十节第二条的回归：声明“不支持中间续跑”的实时任务，
        // 续跑请求必须被明确拒绝，状态一个字都不改，可续列表里也不许出现它。
        Console.WriteLine("scenario: resume.realtime");
        using var window = new TestWindow(1280, 720);
        var templates = PickupFixtures.WriteTemplates(Path.Combine(Path.GetTempPath(), "xy-pickup", "interact.json"));
        var start = await Send(Methods.StartTask, new System.Text.Json.Nodes.JsonObject
        {
            ["taskId"] = "pickup.rows",
            ["hwnd"] = $"0x{window.Handle:X}",
            ["captureMode"] = "Wgc",
            ["targetFps"] = 15,
            ["templates"] = templates,
            ["maxRounds"] = 4000,
            ["maxClicks"] = 2,
            ["delayMs"] = 50,
        }, 20000);
        Check(start?.Error is null, $"启动实时任务（{start?.Error}）");
        var runId = Text(start?.Data, "runId");
        Check(runId.Length > 0, $"拿到 runId（{runId}）");
        await Task.Delay(1500);

        // 中途取消：这就是老毛病里“中途取消时仍写了检查点”的那种运行。
        await Send(Methods.Stop, null, 20000);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 10000)
        {
            var probe = await Send(Methods.QueryState, null, 5000);
            if (Text(probe?.Data, "state") is not ("running" or "starting")) break;
            await Task.Delay(100);
        }

        var before = await Send(Methods.QueryState);
        var stateBefore = Text(before?.Data, "state");
        var listed = before?.Data?["resumableRuns"] as System.Text.Json.Nodes.JsonArray;
        var leaked = listed?.Any(r => Text(r, "taskId") == "pickup.rows") == true;
        Check(!leaked, $"可续列表里没有实时任务（{listed?.Count ?? 0} 条）");

        var resume = await Send(Methods.StartTask, new System.Text.Json.Nodes.JsonObject
        {
            ["taskId"] = "pickup.rows",
            ["hwnd"] = $"0x{window.Handle:X}",
            ["captureMode"] = "Wgc",
            ["targetFps"] = 15,
            ["templates"] = templates,
            ["resumeFrom"] = runId,
        }, 20000);
        Check(resume?.Error == "resume-unavailable:not-resumable", $"续跑被明确拒绝（{resume?.Error}）");

        var after = await Send(Methods.QueryState);
        Check(Text(after?.Data, "state") == stateBefore, $"状态没被改（{Text(after?.Data, "state")}）");
        Check(Text(after?.Data, "runningTask").Length == 0, "没有任务被偷偷拉起来");

        await Send(Methods.Stop);
        await Task.Delay(500);
    }

    else if (scenario is "capture.wgc" or "capture.perf")
    {
        // 0-3/0-4 验收：用自建四色窗口当“游戏”，像素与几何都可判定，不依赖真游戏在跑。
        var isPerf = scenario == "capture.perf";
        using var window = new TestWindow(isPerf ? 1920 : 1280, isPerf ? 1080 : 720);
        Console.WriteLine($"scenario: {scenario}  test window=0x{window.Handle:X} client={window.ClientWidth}x{window.ClientHeight}");

        var start = await Send(Methods.StartTask, new System.Text.Json.Nodes.JsonObject
        {
            ["taskId"] = "capture.smoke",
            ["hwnd"] = $"0x{window.Handle:X}",
            ["captureMode"] = "Wgc",
            // 显式给帧率：否则沿用上一个场景留在 Worker 里的配置（比如 config-pause 留下的 10fps），
            // 单跑绿、连跑红，很难判是不是真的退化。
            ["targetFps"] = 30,
        });
        Check(start?.Error is null, $"启动采集（{start?.Error}）");
        await Task.Delay(1500);

        var state = await Send(Methods.QueryState);
        var mode = Text(state?.Data, "captureMode");
        var fallback = Text(state?.Data, "captureFallback");
        Check(mode == "Wgc", $"实际模式 WGC（{mode}，fallback={fallback}）");
        Check(fallback.Length == 0, "未发生降级");
        Check(Num(state?.Data, "fps") >= 20, $"WGC 出帧 fps={Num(state?.Data, "fps"):F1}");

        if (!isPerf)
        {
            Check(Text(state?.Data, "frameSize") == $"{window.ClientWidth}x{window.ClientHeight}",
                $"帧尺寸等于客户区（{Text(state?.Data, "frameSize")}）");

            var full = await Send(Methods.CapturePreview);
            Check(full?.Error is null, $"取预览（{full?.Error}）");
            Check(Int(full?.Data, "width") == window.ClientWidth && Int(full?.Data, "height") == window.ClientHeight,
                $"预览尺寸 {Int(full?.Data, "width")}x{Int(full?.Data, "height")}");
            Check(Text(full?.Data, "format") == "Bgr24", $"默认输出 Bgr24（{Text(full?.Data, "format")}）");
            var b = Num(full?.Data, "b");
            var g = Num(full?.Data, "g");
            var rAvg = Num(full?.Data, "r");
            Check(Math.Abs(b - 127) < 30 && Math.Abs(g - 127) < 30 && Math.Abs(rAvg - 127) < 30,
                $"四象限均值平衡 b={b:F0} g={g:F0} r={rAvg:F0}");

            // 左上 1/4 = 红：验证 ROI 裁剪的左上偏移
            var q = window.ClientWidth / 2;
            var h2 = window.ClientHeight / 2;
            var setTl = await Send(Methods.SetConfig, new System.Text.Json.Nodes.JsonObject
            {
                ["region"] = new System.Text.Json.Nodes.JsonObject { ["x"] = 0, ["y"] = 0, ["w"] = q, ["h"] = h2 },
            });
            Check(setTl?.Error is null, $"设置左上 ROI（{setTl?.Error}）");
            await Task.Delay(700);
            var tl = await Send(Methods.CapturePreview);
            Check(Int(tl?.Data, "width") == q && Int(tl?.Data, "height") == h2, $"ROI 帧尺寸 = ROI（{Int(tl?.Data, "width")}x{Int(tl?.Data, "height")}）");
            Check(Num(tl?.Data, "r") > 200 && Num(tl?.Data, "g") < 40 && Num(tl?.Data, "b") < 40,
                $"左上 ROI 是红色 r={Num(tl?.Data, "r"):F0} g={Num(tl?.Data, "g"):F0} b={Num(tl?.Data, "b"):F0}");

            // 右下 1/4 = 白：验证 ROI 裁剪的左上偏移同时作用于 x、y
            var setBr = await Send(Methods.SetConfig, new System.Text.Json.Nodes.JsonObject
            {
                ["region"] = new System.Text.Json.Nodes.JsonObject { ["x"] = q, ["y"] = h2, ["w"] = q, ["h"] = h2 },
            });
            Check(setBr?.Error is null, $"设置右下 ROI（{setBr?.Error}）");
            await Task.Delay(700);
            var br = await Send(Methods.CapturePreview);
            Check(Num(br?.Data, "r") > 200 && Num(br?.Data, "g") > 200 && Num(br?.Data, "b") > 200,
                $"右下 ROI 是白色 r={Num(br?.Data, "r"):F0} g={Num(br?.Data, "g"):F0} b={Num(br?.Data, "b"):F0}");
            Check(Text(br?.Data, "clientRect").Contains($"{q}", StringComparison.Ordinal),
                $"ClientRect 已随 ROI 偏移（{Text(br?.Data, "clientRect")}）");

            // 输出格式热切换：Bgra32 也该得到同样的均值
            var setFmt = await Send(Methods.SetConfig, new System.Text.Json.Nodes.JsonObject { ["outputFormat"] = "bgra32", ["framePoolSize"] = 3 });
            Check(setFmt?.Error is null, $"热更 outputFormat/framePoolSize（{setFmt?.Error}）");
            await Task.Delay(700);
            var bgra = await Send(Methods.CapturePreview);
            Check(Text(bgra?.Data, "format") == "Bgra32", $"输出格式已切 Bgra32（{Text(bgra?.Data, "format")}）");
            Check(Num(bgra?.Data, "r") > 200 && Math.Abs(Num(bgra?.Data, "r") - Num(br?.Data, "r")) < 20, "切格式后像素值一致");

            var badFmt = await Send(Methods.SetConfig, new System.Text.Json.Nodes.JsonObject { ["outputFormat"] = "gray8" });
            Check(badFmt?.Error?.StartsWith("config-invalid", StringComparison.Ordinal) == true, "非法 outputFormat 被拒绝");
        }

        // WGC → BitBlt 切换：同一条链路必须两种实现都能跑
        if (isPerf)
        {
            // 先在 WGC 下采 4 秒，再切 BitBlt 采 4 秒：同窗口、同帧率，才有可比性。
            await Task.Delay(1500);
            var wgcCpu = SampleWorker(workerPid, 4000);
            var wgcAfter = await Send(Methods.QueryState);
            var wgcCopy = Num(wgcAfter?.Data, "copyMs");
            Console.WriteLine($"  WGC    fps={Num(wgcAfter?.Data, "fps"):F1} copyMs={wgcCopy:F2} " +
                              $"readback={Num(wgcAfter?.Data, "readbackMs"):F2} pack={Num(wgcAfter?.Data, "packMs"):F2} " +
                              $"cpu={wgcCpu.cpu:F1}% ws={wgcCpu.wsMb:F0}MB priv={wgcCpu.privMb:F0}MB dropped={Int(wgcAfter?.Data, "dropped")}");
            Check(Num(wgcAfter?.Data, "readbackMs") + Num(wgcAfter?.Data, "packMs") < 6.0,
                $"单帧回读+打包 < 6ms（{Num(wgcAfter?.Data, "readbackMs") + Num(wgcAfter?.Data, "packMs"):F2}ms）");
            Check(Num(wgcAfter?.Data, "fps") >= 25, $"WGC 1080p fps={Num(wgcAfter?.Data, "fps"):F1}");

            var totalFrames = Num(wgcAfter?.Data, "totalFrames") + Int(wgcAfter?.Data, "dropped");
            var dropRate = totalFrames > 0 ? Int(wgcAfter?.Data, "dropped") / totalFrames : 0;
            Check(dropRate < 0.05, $"WGC 丢帧率 {dropRate:P1}");

            var toBit = await Send(Methods.SetConfig, new System.Text.Json.Nodes.JsonObject { ["captureMode"] = "BitBlt" });
            Check(toBit?.Error is null && Text(toBit?.Data, "captureMode") == "BitBlt", $"切到 BitBlt（{toBit?.Error}）");
            await Task.Delay(1500);
            var bitCpu = SampleWorker(workerPid, 4000);
            var bitAfter = await Send(Methods.QueryState);
            Console.WriteLine($"  BitBlt fps={Num(bitAfter?.Data, "fps"):F1} copyMs={Num(bitAfter?.Data, "copyMs"):F2} " +
                              $"cpu={bitCpu.cpu:F1}% ws={bitCpu.wsMb:F0}MB priv={bitCpu.privMb:F0}MB dropped={Int(bitAfter?.Data, "dropped")}");
            Console.WriteLine($"  CPU 对比：WGC {wgcCpu.cpu:F1}% vs BitBlt {bitCpu.cpu:F1}%（单核占用）");
            Check(wgcCpu.cpu < bitCpu.cpu, $"WGC CPU 低于 BitBlt（{wgcCpu.cpu:F1}% vs {bitCpu.cpu:F1}%）");
        }
        else
        {
            // WGC → BitBlt → WGC 往返：同一条链路两种实现都要能跑，且切回不留降级标记
            var toBit = await Send(Methods.SetConfig, new System.Text.Json.Nodes.JsonObject { ["captureMode"] = "BitBlt" });
            Check(toBit?.Error is null && Text(toBit?.Data, "captureMode") == "BitBlt", $"切到 BitBlt（{toBit?.Error}）");
            await Task.Delay(1200);

            var bitState = await Send(Methods.QueryState);
            Check(Text(bitState?.Data, "captureMode") == "BitBlt" && Num(bitState?.Data, "fps") > 0,
                $"BitBlt 在跑 fps={Num(bitState?.Data, "fps"):F1}");

            // BitBlt 从屏幕 DC 取像素，窗口被别的窗口挡住时取到的是遮挡物——这是它的固有局限，
            // 所以这里只判“能取到 ROI 尺寸的帧”，颜色只打印不断言（WGC 那边才判颜色）。
            var bitPreview = await Send(Methods.CapturePreview);
            Check(bitPreview?.Error is null
                  && Int(bitPreview?.Data, "width") == window.ClientWidth / 2
                  && Int(bitPreview?.Data, "height") == window.ClientHeight / 2,
                $"BitBlt 也能取到帧（{Int(bitPreview?.Data, "width")}x{Int(bitPreview?.Data, "height")}）；r={Num(bitPreview?.Data, "r"):F0}（被遮挡时会偏暗）");

            var back = await Send(Methods.SetConfig, new System.Text.Json.Nodes.JsonObject { ["captureMode"] = "Wgc", ["region"] = null });
            Check(back?.Error is null && Text(back?.Data, "captureMode") == "Wgc", "切回 WGC 且 region 归零");
            await Task.Delay(1000);
            var backState = await Send(Methods.QueryState);
            Check(Text(backState?.Data, "captureMode") == "Wgc", "切回后模式为 WGC");
            Check(Text(backState?.Data, "captureFallback").Length == 0, "切回后无降级标记");
        }

        await Send(Methods.Stop);
        await Task.Delay(500);
    }
    else if (scenario == "replay.determinism")
    {
        // 0-6 门禁：录一段“帧 + 动作”，再回放 5 次，5 次的动作序列必须完全一致。
        using var window = new TestWindow(640, 360);
        Console.WriteLine($"scenario: replay.determinism  test window=0x{window.Handle:X} client={window.ClientWidth}x{window.ClientHeight}");

        var start = await Send(Methods.StartTask, new System.Text.Json.Nodes.JsonObject
        {
            ["taskId"] = "capture.smoke",
            ["hwnd"] = $"0x{window.Handle:X}",
            ["captureMode"] = "Wgc",
            ["targetFps"] = 15, // 回放只需要可复现的帧，不需要 30fps——录制体积直接减半
        });
        Check(start?.Error is null, $"启动采集（{start?.Error}）");
        await Task.Delay(1500);

        var recordingName = $"replay-{DateTime.Now:HHmmss}";
        var recordStart = await Send(Methods.RecordStart, new System.Text.Json.Nodes.JsonObject { ["name"] = recordingName });
        Check(recordStart?.Error is null, $"开始录制（{recordStart?.Error}）");
        var recordingDir = Text(recordStart?.Data, "directory");

        // demo.actions 是固定 5 次点击的脚本任务：点的是测试窗口，不碰游戏。
        var demo = await Send(Methods.StartTask, new System.Text.Json.Nodes.JsonObject
        {
            ["taskId"] = "demo.actions",
            ["hwnd"] = $"0x{window.Handle:X}",
            ["captureMode"] = "Wgc",
            ["targetFps"] = 15,
        });
        Check(demo?.Error is null, $"执行录制动作（{demo?.Error}）");
        await Task.Delay(3000);

        var recordStop = await Send(Methods.RecordStop);
        Check(recordStop?.Error is null, $"停止录制（{recordStop?.Error}）");
        var frames = Int(recordStop?.Data, "frames");
        var actions = Int(recordStop?.Data, "actions");
        Check(frames >= 10, $"录到帧 frames={frames}");
        Check(actions >= 10, $"录到动作 actions={actions}（5 次点击 = 15 条原子动作）");

        var hashes = new List<string>();
        string? expectedHash = null;
        var replayFailed = 0;
        for (var run = 1; run <= 5; run++)
        {
            var replay = await Send(Methods.ReplayRun, new System.Text.Json.Nodes.JsonObject
            {
                ["recording"] = recordingDir,
                ["timeoutMs"] = 15000,
            });
            if (replay?.Error is not null)
            {
                replayFailed++;
                Console.WriteLine($"  回放第 {run} 次失败：{replay.Error}");
                continue;
            }

            var data = replay!.Data;
            var hash = Text(data, "hash");
            hashes.Add(hash);
            expectedHash ??= Text(data, "expected");
            Console.WriteLine($"  回放 {run}: hash={hash} actions={Int(data, "actions")} 录制动作={Int(data, "expectedActions")}");
            Check(Int(data, "actions") == Int(data, "expectedActions"),
                $"第 {run} 次回放动作条数与录制一致（{Int(data, "actions")}/{Int(data, "expectedActions")}）");
        }

        Check(replayFailed == 0, $"5 次回放全部成功（失败 {replayFailed} 次）");
        Check(hashes.Count == 5 && hashes.Distinct().Count() == 1, $"5 次回放动作序列一致（{string.Join(",", hashes)}）");
        Check(expectedHash is not null && hashes.Count > 0 && hashes[0] == expectedHash,
            $"回放动作序列等于录制动作序列（{hashes.FirstOrDefault()} vs {expectedHash}）");

        await Send(Methods.Stop);
        await Task.Delay(500);
    }
    else if (scenario == "replay.stop")
    {
        // 0-8 现象 B 门禁：回放是长命令，起跑后读循环必须还能收 Stop。
        // 拆分前 ReplayRun 在读循环里同步跑完，那 10 秒里 Stop / QueryState 全排在管道里进不来。
        using var window = new TestWindow(640, 360);
        Console.WriteLine($"scenario: replay.stop  test window=0x{window.Handle:X} client={window.ClientWidth}x{window.ClientHeight}");

        // 顺手验收任务注册表：拼错的 id 必须明确拒绝，不能静默落回采集冒烟还报成功。
        var typo = await Send(Methods.StartTask, new System.Text.Json.Nodes.JsonObject
        {
            ["taskId"] = "capture.smoke.typo",
            ["hwnd"] = $"0x{window.Handle:X}",
        });
        Check(typo?.Error?.StartsWith("unknown-task:", StringComparison.Ordinal) == true,
            $"拼错 taskId 被拒绝（{typo?.Error}）");

        var start = await Send(Methods.StartTask, new System.Text.Json.Nodes.JsonObject
        {
            ["taskId"] = "capture.smoke",
            ["hwnd"] = $"0x{window.Handle:X}",
            ["captureMode"] = "Wgc",
            ["targetFps"] = 15,
        });
        Check(start?.Error is null, $"启动采集（{start?.Error}）");
        await Task.Delay(1500);

        var recordingName = $"replay-stop-{DateTime.Now:HHmmss}";
        var recordStart = await Send(Methods.RecordStart, new System.Text.Json.Nodes.JsonObject { ["name"] = recordingName });
        Check(recordStart?.Error is null, $"开始录制（{recordStart?.Error}）");
        var recordingDir = Text(recordStart?.Data, "directory");

        // 复用固定动作脚本录一小段：回放里 500ms 一定跑不完，才测得到“中途 Stop”。
        var demo = await Send(Methods.StartTask, new System.Text.Json.Nodes.JsonObject
        {
            ["taskId"] = "demo.actions",
            ["hwnd"] = $"0x{window.Handle:X}",
            ["captureMode"] = "Wgc",
            ["targetFps"] = 15,
        });
        Check(demo?.Error is null, $"执行录制动作（{demo?.Error}）");
        await Task.Delay(3000);

        var recordStop = await Send(Methods.RecordStop);
        Check(recordStop?.Error is null, $"停止录制（{recordStop?.Error}）");
        var recordedActions = Int(recordStop?.Data, "actions");
        Check(recordedActions >= 10, $"录到动作 actions={recordedActions}");

        // 起回放但不等它完成；500ms 后再发 Stop，这是拆分前会卡死的时序。
        var replay = await Begin(Methods.ReplayRun, new System.Text.Json.Nodes.JsonObject
        {
            ["recording"] = recordingDir,
            ["timeoutMs"] = 15000,
        });
        await Task.Delay(500);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var stop = await Send(Methods.Stop, null, 3000);
        stopwatch.Stop();
        Check(stop?.Error is null, $"回放期间 Stop 被受理（{stop?.Error}）");
        Check(stopwatch.ElapsedMilliseconds <= 1000, $"Stop 回包 ≤1s（{stopwatch.ElapsedMilliseconds}ms）");

        // 回放自己的请求也必须收到完成包：取消不是“让请求悬着”。
        var replayReply = await Task.WhenAny(replay.Reply, Task.Delay(5000)) == replay.Reply
            ? await replay.Reply
            : null;
        Check(replayReply is not null, "ReplayRun 收到完成包（未悬空）");
        var replayError = replayReply?.Error ?? string.Empty;
        Check(replayError.Contains("cancel", StringComparison.OrdinalIgnoreCase),
            $"回放被取消（{replayError}）");

        // 假输入停在中断处：已执行动作数必须小于录制动作总数（真跑完就会相等）。
        var actions = Int(replayReply?.Data, "actions");
        var expectedActions = Int(replayReply?.Data, "expectedActions");
        Check(expectedActions > 0 && actions < expectedActions,
            $"假输入停在中断处（{actions}/{expectedActions}）");

        var state = await Send(Methods.QueryState);
        Check(Text(state?.Data, "state") == "idle", $"状态回 idle（{Text(state?.Data, "state")}）");
        Check(state?.Data?["runningTask"] is null, "没有残留运行任务");

        // M3 门禁：Stop 之后立刻开新任务，晚到的回放收尾不能把 running 改回 idle。
        // （时间窗很小，这条不是确定性复现，但能挡住“无条件写状态”这类明显回退。）
        var relaunch = await Send(Methods.StartTask, new System.Text.Json.Nodes.JsonObject
        {
            ["taskId"] = "capture.longrun",
            ["hwnd"] = $"0x{window.Handle:X}",
            ["captureMode"] = "Wgc",
            ["targetFps"] = 15,
        });
        Check(relaunch?.Error is null, $"Stop 后立刻重启任务（{relaunch?.Error}）");
        await Task.Delay(300);
        var liveState = await Send(Methods.QueryState);
        Check(Text(liveState?.Data, "state") == "running",
            $"新任务的 running 没被晚到的收尾改回 idle（{Text(liveState?.Data, "state")}）");

        await Send(Methods.Stop);
        await Task.Delay(500);
    }

    else if (scenario == "replay.settle")
    {
        // 场景实现在 ReplayScenarios.cs：这个文件已经两千多行，新逻辑不再往里堆。
        await ReplayScenarios.ReplaySettleAsync(new ScenarioIo(Send, Begin, Check));
    }

    else if (scenario == "record.stop")
    {
        await ReplayScenarios.RecordStopAsync(new ScenarioIo(Send, Begin, Check));
    }

    else if (scenario == "capture.leak")
    {
        // 句柄专项：先测再决定修不修（0-7 的 +240/轮 是旧版本数据）。实现在 ObserveScenarios.cs。
        await ObserveScenarios.CaptureLeakAsync(new ScenarioIo(Send, Begin, Check, () => workerPid));
    }

    else if (scenario == "capture.static")
    {
        // 静止画面专项（M2 收口）：内容帧龄该老就老，确认龄必须一直新。
        await CaptureStaticScenario.RunAsync(new ScenarioIo(Send, Begin, Check));
    }

    else if (scenario == "interruption.minimize")
    {
        // “8 小时挂机不误点”的自动化验收：最小化→等住→还原→任务自己跑完。
        await ObserveScenarios.InterruptionMinimizeAsync(new ScenarioIo(Send, Begin, Check, () => workerPid));
    }

    else if (scenario == "input.drift")
    {
        // 0-5 门禁：1000 次绝对移动零漂移。每次探测都在 Worker 内部发移动 + 回读 GetCursorPos，
        // 坐标换算、DPI 与虚拟桌面映射只要有一处错，累计误差会在网格边缘暴露出来。
        using var window = new TestWindow(640, 360);
        Console.WriteLine($"scenario: input.drift  test window=0x{window.Handle:X}");

        var start = await Send(Methods.StartTask, new System.Text.Json.Nodes.JsonObject
        {
            ["taskId"] = "capture.smoke",
            ["hwnd"] = $"0x{window.Handle:X}",
            ["captureMode"] = "Wgc",
            ["targetFps"] = 10, // 探测是同步串行的，帧率调低以免采集线程和输入抢 CPU 影响 30ms 回读窗口
        });
        Check(start?.Error is null, $"启动任务（{start?.Error}）");
        await Task.Delay(1200);
        // 先确认这台机器真的收鼠标注入：锁屏、远程会话断开、或者跑在无交互桌面上时，
        // SendInput / SetCursorPos 都会被系统直接吞掉，光标纹丝不动。
        // 这时如果照样跑 1000 次，只会得到“命中率 0%”的假红，所以先做一次两点的可行性探测。
        async Task<(int x, int y)?> ProbePoint(int x, int y)
        {
            var r = await Send(Methods.InputProbe, new System.Text.Json.Nodes.JsonObject
            {
                ["x"] = x,
                ["y"] = y,
                ["click"] = false,
            }, timeoutMs: 3000);
            if (r?.Error is not null || r?.Data is null) return null;
            return (Int(r.Data, "cursorX"), Int(r.Data, "cursorY"));
        }

        var reachA = await ProbePoint(100, 100);
        var reachB = await ProbePoint(Screens.Width - 200, Screens.Height - 200);
        var blocked = reachA is null || reachB is null
            || (Math.Abs(reachA.Value.x - reachB.Value.x) < 5 && Math.Abs(reachA.Value.y - reachB.Value.y) < 5);
        if (blocked)
        {
            Console.WriteLine($"  跳过：当前桌面不接受鼠标注入（A={reachA} B={reachB}），锁屏或无交互会话下无法测漂移");
            Check((await Send(Methods.QueryState))?.Error is null, "跳过前状态可查");
        }
        else
        {

        var cols = 40;
        var rows = 25;
        var maxErr = 0;
        var hits = 0;
        var total = 0;
        var unsettled = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        for (var row = 0; row < rows; row++)
        {
            for (var col = 0; col < cols; col++)
            {
                // 网格按“主屏实际尺寸”生成，不再写死 1920×1080：非 1080p 桌面上写死的点会落到屏幕外，
                // 同一构建的 maxErr 能从 1px 跳到 353px（评审 H.3）。留 100px 边距避开任务栏与屏幕边缘取整。
                // 步长至少 1px：主屏小于 200px（无显示会话/极端环境）时不能生成负步长，
                // 否则网格点会跑到屏幕外，光标被系统夹住 → maxErr 假红。
                var stepX = Math.Max(1, (Screens.Width - 200) / (cols - 1));
                var stepY = Math.Max(1, (Screens.Height - 200) / (rows - 1));
                var x = 100 + col * stepX;
                var y = 100 + row * stepY;
                var click = (col + row) % 20 == 0;

                var probe = await Send(Methods.InputProbe, new System.Text.Json.Nodes.JsonObject
                {
                    ["x"] = x,
                    ["y"] = y,
                    ["click"] = click,
                }, timeoutMs: 3000);

                total++;
                if (probe?.Error is not null)
                {
                    Console.WriteLine($"  探测 ({x},{y}) 失败：{probe.Error}");
                    continue;
                }

                if (probe?.Data is null)
                {
                    Console.WriteLine($"  探测 ({x},{y}) 没有回数据，跳过");
                    continue;
                }

                var dx = Int(probe.Data, "dx");
                var dy = Int(probe!.Data, "dy");
                var err = Math.Max(Math.Abs(dx), Math.Abs(dy));
                if (err <= 1) hits++;
                if (probe.Data?["settled"]?.GetValue<bool>() == false) unsettled++;
                if (err > maxErr) maxErr = err;
            }
        }

        sw.Stop();
        var rate = total == 0 ? 0 : hits * 100.0 / total;
        Console.WriteLine($"  探测 {total} 次 用时 {sw.ElapsedMilliseconds}ms 命中率 {rate:F1}% maxErr={maxErr}px 未稳定={unsettled}");
        Check(total == 1000, $"探测次数满 1000（{total}）");
        Check(maxErr <= 1, $"最大偏差 ≤1px（{maxErr}px）");
        Check(rate >= 95, $"命中率 ≥95%（{rate:F1}%）");
        Check(unsettled <= 10, $"30ms 内未稳定的次数极少（{unsettled}）");

        var after = await Send(Methods.QueryState);
        Check(Int(after?.Data, "heldKeys") == 0, $"探测结束后没有残留按键（heldKeys={Int(after?.Data, "heldKeys")}）");
        Check(Int(after?.Data, "heldButtons") == 0, $"探测结束后没有残留鼠标键（heldButtons={Int(after?.Data, "heldButtons")}）");

        }

        await Send(Methods.Stop);
        await Task.Delay(500);
    }
    else if (scenario == "input.heldkeys")
    {
        // 0-5 门禁：跑完任务/停止之后，台账必须归零且盘上文件为空——这是“异常退出无卡键”的另一半。
        using var window = new TestWindow(640, 360);
        Console.WriteLine($"scenario: input.heldkeys  test window=0x{window.Handle:X}");

        var start = await Send(Methods.StartTask, new System.Text.Json.Nodes.JsonObject
        {
            ["taskId"] = "capture.smoke",
            ["hwnd"] = $"0x{window.Handle:X}",
            ["captureMode"] = "Wgc",
            ["targetFps"] = 10,
        });
        Check(start?.Error is null, $"启动任务（{start?.Error}）");
        await Task.Delay(1200);

        var probe = await Send(Methods.InputProbe, new System.Text.Json.Nodes.JsonObject
        {
            ["x"] = 400,
            ["y"] = 400,
            ["click"] = true,
        }, timeoutMs: 3000);
        Check(probe?.Error is null, $"探测+点击（{probe?.Error}）");

        var held = await Send(Methods.QueryState);
        Check(Int(held?.Data, "heldKeys") == 0, $"点击后无残留按键（{Int(held?.Data, "heldKeys")}）");
        Check(Int(held?.Data, "heldButtons") == 0, $"点击后无残留鼠标键（{Int(held?.Data, "heldButtons")}）");

        var stop = await Send(Methods.Stop, null, timeoutMs: 3000);
        Check(stop?.Error is null, "Stop 被接受");

        var idle = await Send(Methods.QueryState);
        Check(Text(idle?.Data, "state") == "idle", $"回到 idle（{Text(idle?.Data, "state")}）");
        Check(Int(idle?.Data, "heldKeys") == 0 && Int(idle?.Data, "heldButtons") == 0, "停止后台账仍为空");

        await Task.Delay(500);
    }
    else if (scenario == "diagnostics")
    {
        // 0-7 门禁：跑一个 8 步任务，再一键导出，断言包里真的能定位到帧号与步骤号。
        using var window = new TestWindow(1280, 720);
        Console.WriteLine($"scenario: diagnostics  test window=0x{window.Handle:X}");

        var start = await Send(Methods.StartTask, new System.Text.Json.Nodes.JsonObject
        {
            ["taskId"] = "capture.longrun",
            ["hwnd"] = $"0x{window.Handle:X}",
            ["captureMode"] = "Wgc",
            ["targetFps"] = 30,
        });
        Check(start?.Error is null, $"启动长跑任务（{start?.Error}）");
        await Task.Delay(2500); // 8 步 × 250ms，跑完才保证步骤时间线有 8 步

        var diag = await Send(Methods.ExportDiagnostics, new System.Text.Json.Nodes.JsonObject
        {
            ["note"] = "scenario",
        }, timeoutMs: 30000);
        Check(diag?.Error is null, $"导出诊断包（{diag?.Error}）");

        var path = Text(diag?.Data, "path");
        var bytes = Int(diag?.Data, "bytes");
        var entries = Int(diag?.Data, "entries");
        var frameSamples = Int(diag?.Data, "frames");
        var stepSamples = Int(diag?.Data, "steps");

        Check(path.Length > 0 && File.Exists(path), $"包文件存在（{Path.GetFileName(path)}）");
        // 体积下限只用来挡“空壳包”：包多大取决于 Worker 跑多久、遥测攒了多少。
        // 1-10 起门禁改跑临时数据目录，一次干净启动只有十几 KB——20KB 的下限会把正常包误判成失败。
        Check(bytes > 8 * 1024 && entries >= 6, $"包体合理（{bytes / 1024.0:F0}KB，{entries} 条目）");
        // 1-10：时间线优先查库，这条断言走 IPC 真跑一遍（不是只在单测里验接口）。
        Check(Int(diag?.Data, "events") > 0, $"时间线读到了库里的事件（{Int(diag?.Data, "events")}）");
        Check(frameSamples >= 20, $"帧样本 ≥20（{frameSamples}）");
        Check(stepSamples >= 8, $"步骤样本 ≥8（{stepSamples}）");
        Check(diag?.Data?["includesFrame"]?.GetValue<bool>() == true, "包含缩略图");

        using (var zip = System.IO.Compression.ZipFile.OpenRead(path))
        {
            Check(zip.Entries.Count >= 6, $"条目数 ≥6（{zip.Entries.Count}）");

            var framesEntry = zip.GetEntry("metrics/frames.csv");
            var stepsEntry = zip.GetEntry("metrics/steps.csv");
            Check(framesEntry is not null && stepsEntry is not null, "帧与步骤时间线都在包里");

            if (framesEntry is not null)
            {
                var csv = new StreamReader(framesEntry.Open()).ReadToEnd().Trim().Split('\n');
                Check(csv.Length >= 21, $"帧时间线行数 ≥21（{csv.Length}）");
                Check(csv[0].StartsWith("seq,", StringComparison.Ordinal), "帧时间线首列是帧号");
                var firstSeq = int.Parse(csv[1].Split(',')[0]);
                Check(firstSeq > 0, $"帧号有效（{firstSeq}）");
            }

            if (stepsEntry is not null)
            {
                var rows = new StreamReader(stepsEntry.Open()).ReadToEnd().Trim().Split('\n');
                Check(rows.Length >= 9, $"步骤时间线行数 ≥9（{rows.Length}，8 步 + 表头）");
                Check(rows.Skip(1).Any(r => r.Contains("sample.0", StringComparison.Ordinal)), "步骤里能看到 sample.0");
                Check(rows.Skip(1).Any(r => r.Contains("sample.7", StringComparison.Ordinal)), "步骤里能看到 sample.7");
                // 每一步都得钉在某一帧上：0 表示"采集还没出过帧"，正常不该出现
                Check(rows.Skip(1).All(r => int.Parse(r.Split(',')[2]) > 0), "每个步骤都带着有效帧号");
            }

            var stateEntry = zip.GetEntry("state.json");
            if (stateEntry is not null)
            {
                var stateText = new StreamReader(stateEntry.Open()).ReadToEnd();
                Check(stateText.Contains("\"captureMode\""), "state.json 带采集模式");
                Check(stateText.Contains("\"heldKeys\""), "state.json 带按键不变式");
            }

            var manifestEntry = zip.GetEntry("manifest.json");
            if (manifestEntry is not null)
            {
                var manifest = System.Text.Json.Nodes.JsonNode.Parse(new StreamReader(manifestEntry.Open()).ReadToEnd())!.AsObject();
                Check(manifest["pid"]!.GetValue<int>() == workerPid, "manifest 的 pid 与握手一致");
                Check(manifest["note"]!.GetValue<string>() == "scenario", "manifest 带上了备注");
            }
        }

        // 换采集模式（WGC → BitBlt）会在管道线程里重建采集源：换源之后帧时间线必须继续，
        // 这正是评审 P1-1"换源后采样静默停摆"的回归门禁。
        var switchMode = await Send(Methods.SetConfig, new System.Text.Json.Nodes.JsonObject { ["captureMode"] = "BitBlt" });
        Check(switchMode?.Error is null, $"切到 BitBlt（{switchMode?.Error}）");
        await Task.Delay(1200);

        var afterSwitch = await Send(Methods.ExportDiagnostics, new System.Text.Json.Nodes.JsonObject
        {
            ["note"] = "after-mode-switch",
            ["includeFrame"] = false,
        }, timeoutMs: 30000);
        Check(afterSwitch?.Error is null, $"换源后再次导出（{afterSwitch?.Error}）");
        Check(afterSwitch?.Data?["includesFrame"]?.GetValue<bool>() == false, "includeFrame=false 时不带图");
        var switchedFrames = Int(afterSwitch?.Data, "frames");
        Check(switchedFrames > 0, $"换源后仍在采样（帧样本 {switchedFrames}）");

        var stop = await Send(Methods.Stop);
        Check(stop?.Error is null, "Stop 收尾");
        await Task.Delay(500);
    }

    else if (scenario is "resume.checkpoint" or "chain.sequence" or "chain.failpolicy")
        await ChainScenarios.RunAsync(scenario, new ScenarioIo(Send, Begin, Check));
    else if (scenario is "pickup.rows")
        await PickupScenario.RunAsync(new ScenarioIo(Send, Begin, Check));
    else if (scenario is "dialog.skip")
        await DialogScenario.RunAsync(new ScenarioIo(Send, Begin, Check));
    else if (scenario is "store.sqlite")
        await StoreScenario.RunAsync(new ScenarioIo(Send, Begin, Check));
    // 1-7：整轮第 23 个场景。传送到点不可逆，端到端只验“接线 + fail-closed + 失败不自动重跑”；
    // 真点下去那一套由第 35 组在 Core 合成帧上覆盖。
    else if (scenario is "teleport.go")
        await TeleportScenario.RunAsync(new ScenarioIo(Send, Begin, Check));
    cts.Cancel();
    try { await pump.WaitAsync(TimeSpan.FromSeconds(2)); } catch { /* 收尾 */ }

    Console.WriteLine($"client done, lastHeartbeat={lastHeartbeat.ToJsonString()}");
    if (failures.Count > 0)
    {
        Console.WriteLine($"{failures.Count} 项失败：{string.Join(" / ", failures)}");
        return 1;
    }

    return 0;
}

internal sealed class FakeFrameSource : IFrameSource
{
    private readonly FramePool _pool = new(3);

    public CaptureMode Mode => CaptureMode.BitBlt;
    public RectI ClientRect { get; private set; } = new(0, 0, 1920, 1080);

    /// <summary>确认龄：假源没有心跳，等于最新帧的内容帧龄（与旧判据一致）。</summary>
    public double FrameConfirmAgeMs => _pool.ConfirmAgeMs;
    public bool IsRunning { get; private set; }
    public CaptureOptions Options { get; private set; } = new();
    public bool Paused { get; private set; }

    public bool TryStart(nint windowHandle, CaptureOptions options, out CaptureFailure failure)
    {
        Options = options;
        IsRunning = true;
        failure = CaptureFailure.None;
        return true;
    }

    public bool ApplyOptions(CaptureOptions options)
    {
        if (!IsRunning) return false;
        Options = options;
        return true;
    }

    public void SetPaused(bool paused) => Paused = paused;

    public void Stop() => IsRunning = false;

    public void PushFrame(int width, int height, byte brightness)
    {
        var buffer = _pool.Rent(width * height * 3);
        if (buffer is null) return;
        Array.Fill(buffer.Pixels, brightness, 0, width * height * 3);
        ClientRect = new RectI(0, 0, width, height);
        _pool.Publish(buffer, new FrameMeta(0, Clock.NowTicks(), ClientRect, width, height, width * 3, PixelFormat.Bgr24));
    }

    public bool TryGetLatest(out FrameLease frame) => _pool.TryGetLatest(out frame);

    public CaptureStats Snapshot() => CaptureStats.Empty with { Mode = CaptureMode.BitBlt };

    public void Dispose() => _pool.Dispose();
}

internal sealed class FakeInput : IInputBackend
{
    public string Name => "fake";
    public InputCapabilities Capabilities => InputCapabilities.KeyPress;
    public void KeyDown(int virtualKey) { }
    public void KeyUp(int virtualKey) { }
    public void MouseMove(int x, int y) { }
    public void MouseDown(InputButton button) { }
    public void MouseUp(InputButton button) { }
    public void Scroll(int clicks) { }
    public void ReleaseAll() { }
    public void Dispose() { }
}

/// <summary>
/// 四色测试窗口：左上红、右上绿、左下蓝、右下白。
/// 用它当“游戏”就能判定 WGC 的三件事——能不能抓到、坐标朝向对不对、ROI 裁剪偏没偏；
/// 换成真游戏反而无法给出确定的像素答案。
/// </summary>
internal sealed class TestWindow : IDisposable
{
    private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;
    private const uint WS_VISIBLE = 0x10000000;
    private const uint WM_PAINT = 0x000F, WM_ERASEBKGND = 0x0014, WM_CLOSE = 0x0010, WM_DESTROY = 0x0002, WM_TIMER = 0x0113;
    private const int SW_SHOW = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; public int Width => Right - Left; public int Height => Bottom - Top; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public nint hdc; public int fErase; public RECT rcPaint; public int fRestore; public int fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] rgbReserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize; public uint style; public nint lpfnWndProc; public int cbClsExtra; public int cbWndExtra;
        public nint hInstance; public nint hIcon; public nint hCursor; public nint hbrBackground;
        public string? lpszMenuName; public string lpszClassName; public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public nint hwnd; public uint message; public nint wParam; public nint lParam; public uint time; public int x, y; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessDpiAwarenessContext(nint context);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool UpdateWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool AdjustWindowRectEx(ref RECT rect, uint style, bool menu, uint exStyle);
    [DllImport("user32.dll")] private static extern nint DefWindowProcW(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(ref MSG msg);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] private static extern nint BeginPaint(nint hwnd, out PAINTSTRUCT ps);
    [DllImport("user32.dll")] private static extern bool EndPaint(nint hwnd, ref PAINTSTRUCT ps);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool InvalidateRect(nint hwnd, nint rect, bool erase);
    [DllImport("user32.dll")] private static extern nint SetTimer(nint hwnd, nint id, uint elapseMs, nint callback);
    [DllImport("user32.dll")] private static extern bool KillTimer(nint hwnd, nint id);
    [DllImport("kernel32.dll")] private static extern uint GetTickCount();
    [DllImport("user32.dll")] private static extern int FillRect(nint hdc, ref RECT rect, nint brush);
    [DllImport("gdi32.dll")] private static extern nint CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);

    private readonly nint _red, _green, _blue, _white;
    private nint _hwnd;
    private readonly Thread _thread;
    private readonly string _className;
    private readonly WndProc _wndProc; // 必须保住委托，否则 GC 回收后窗口过程地址失效

    /// <param name="animated">
    /// 是否让窗口内容一直在动。绝大多数场景要动（WGC 只在内容变化时出帧，不动就测不到 fps）；
    /// 只有 capture.static 要不动——它验的正是“画面静止时任务还看得见吗”（M2 收口）。
    /// </param>
    public TestWindow(int clientWidth, int clientHeight, bool animated = true)
    {
        _className = $"XingYuanTestWindow{Guid.NewGuid():N}";
        _wndProc = WndProcImpl;
        _red = CreateSolidBrush(0x0000FF);
        _green = CreateSolidBrush(0x00FF00);
        _blue = CreateSolidBrush(0xFF0000);
        _white = CreateSolidBrush(0xFFFFFF);

        ClientWidth = clientWidth;
        ClientHeight = clientHeight;

        // 窗口必须在“跑消息循环的那个线程”上创建：窗口消息只会派给创建它的线程，
        // 在主线程建窗口、另开线程 GetMessage，WM_PAINT/WM_TIMER 永远不会被处理，
        // 表现就是“WGC 只出一帧”（这轮实测踩过）。
        var ready = new ManualResetEventSlim(false);
        _thread = new Thread(() =>
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                style = 0x0003,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = GetModuleHandleW(null),
                lpszClassName = _className,
            };
            RegisterClassExW(ref wc);

            var rect = new RECT { Left = 0, Top = 0, Right = clientWidth, Bottom = clientHeight };
            AdjustWindowRectEx(ref rect, WS_OVERLAPPEDWINDOW, false, 0);
            _hwnd = CreateWindowExW(0, _className, "XingYuan 采集测试窗口", WS_OVERLAPPEDWINDOW | WS_VISIBLE,
                0, 0, rect.Width, rect.Height, 0, 0, wc.hInstance, 0);
            ShowWindow(_hwnd, SW_SHOW);
            UpdateWindow(_hwnd);
            // 点击要被 Worker 的输入守门放行，窗口必须真的是前台：守门查的是全系统前台窗口。
            SetForegroundWindow(_hwnd);
            // 同时置顶贴左上角：自测里的点击按屏幕坐标发，必须保证那个坐标上就是测试窗口本身。
            SetWindowPos(_hwnd, -1 /* HWND_TOPMOST */, 0, 0, rect.Width, rect.Height, 0x0001 | 0x0002);

            // WGC 只在“内容有变化”时才投递新帧：静止窗口只会给出一帧，
            // 所以绝大多数测试窗口必须自己动起来，否则 fps 永远是 0，ROI/格式热更也无从验证。
            // capture.static 例外：它要的就是“只有一帧、之后彻底停住”的那种窗口。
            if (animated) SetTimer(_hwnd, 1, 16, 0);
            ready.Set();

            while (GetMessageW(out var msg, 0, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        })
        { IsBackground = true, Name = "test-window-pump" };
        _thread.Start();
        ready.Wait(TimeSpan.FromSeconds(3));
    }

    public nint Handle => _hwnd;
    public int ClientWidth { get; }
    public int ClientHeight { get; }

    public static void EnableDpiAwareness()
    {
        try { SetProcessDpiAwarenessContext(-4); } catch { /* 老系统没有这个 API，忽略 */ }
    }

    private nint WndProcImpl(nint hwnd, uint msg, nint w, nint l)
    {
        switch (msg)
        {
            case WM_PAINT:
            {
                var hdc = BeginPaint(hwnd, out var ps);
                if (GetClientRect(hwnd, out var rc))
                {
                    var midX = rc.Width / 2;
                    var midY = rc.Height / 2;
                    Fill(hdc, 0, 0, midX, midY, _red);
                    Fill(hdc, midX, 0, rc.Width, midY, _green);
                    Fill(hdc, 0, midY, midX, rc.Height, _blue);
                    Fill(hdc, midX, midY, rc.Width, rc.Height, _white);

                    // 沿对角线跑一个 8x8 方块：只为制造“内容变化”，面积占比 <0.01%，不影响通道均值判定。
                    // 最小化/还原瞬间客户区可能是 0×0，`% rc.Width` 就是除零；WndProc 里抛异常会直接把
                    // 整个进程带走（interruption.minimize 曾在最小化后 1.2s 静默崩掉，退出码 0xC0000409）。
                    if (rc.Width > 8 && rc.Height > 8)
                    {
                        var tick = GetTickCount();
                        var px = (int)(tick / 8 % (uint)rc.Width);
                        var py = (int)(tick / 8 % (uint)rc.Height);
                        Fill(hdc, px, py, px + 8, py + 8, _white);
                    }
                }

                EndPaint(hwnd, ref ps);
                return 0;
            }
            case WM_TIMER:
                InvalidateRect(hwnd, 0, false);
                return 0;
            case WM_ERASEBKGND:
                return 1; // 自己画，避免闪烁
            case WM_CLOSE:
                DestroyWindow(hwnd);
                return 0;
            case WM_DESTROY:
                KillTimer(hwnd, 1);
                PostQuitMessage(0);
                return 0;
            default:
                return DefWindowProcW(hwnd, msg, w, l);
        }
    }

    private static void Fill(nint hdc, int left, int top, int right, int bottom, nint brush)
    {
        var rect = new RECT { Left = left, Top = top, Right = right, Bottom = bottom };
        FillRect(hdc, ref rect, brush);
    }

    public void Dispose()
    {
        if (_hwnd != 0)
        {
            DestroyWindow(_hwnd);
        }

        _thread.Join(TimeSpan.FromSeconds(2));
        DeleteObject(_red);
        DeleteObject(_green);
        DeleteObject(_blue);
        DeleteObject(_white);
    }

    private delegate nint WndProc(nint hwnd, uint msg, nint w, nint l);
}








