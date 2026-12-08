using System.Text;
using XingYuan.Core;
using XingYuan.Core.Capture;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Input;
using XingYuan.Core.Ipc;
using XingYuan.Core.Logging;
using XingYuan.Core.Navigation;
using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

Console.OutputEncoding = Encoding.UTF8;

// 集成模式：--pipe <name> 连真实 Worker，发指令、收心跳，用来验证 IPC 闭环（不需要游戏在跑）。
var pipeArgIndex = Array.FindIndex(args, a => a == "--pipe");
if (pipeArgIndex >= 0 && pipeArgIndex + 1 < args.Length)
{
    var scenario = args.FirstOrDefault(a => a.StartsWith("--scenario=", StringComparison.Ordinal))?.Split('=')[1];
    return await RunClientAsync(args[pipeArgIndex + 1], scenario);
}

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
    Check(outcome2.Status == TaskRunStatus.Failed && outcome2.Reason == "resume-not-implemented", "未实现的续跑策略被拒绝");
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

Console.WriteLine();
if (failures.Count == 0)
{
    Console.WriteLine("ALL PASSED");
    return 0;
}

Console.WriteLine($"{failures.Count} 项失败：{string.Join(" / ", failures)}");
return 1;

// ── 测试替身 ──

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

    async Task<WireMessage?> Send(string method, System.Text.Json.Nodes.JsonNode? data = null, int timeoutMs = 5000)
    {
        long id;
        lock (gate) id = ++seq;
        var tcs = new TaskCompletionSource<WireMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate) pending[id] = tcs;
        await PipeFraming.WriteAsync(pipe, WireMessage.Command(id, method, data));
        var winner = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
        return winner == tcs.Task ? tcs.Task.Result : null;
    }

    void Check(bool ok, string name) { Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {name}"); if (!ok) failures.Add(name); }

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
        Console.WriteLine("scenario: config-pause");
        var start = await Send(Methods.StartTask, new System.Text.Json.Nodes.JsonObject { ["taskId"] = "capture.smoke" });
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
        Check(fpsAfterResume > 0, $"恢复后重新出帧（fps={fpsAfterResume:F1}）");

        await Send(Methods.Stop);
        await Task.Delay(500);
    }
    else if (scenario == "pause-task")
    {
        // 任务级暂停：长跑任务在节点边界停住，Resume 后继续并跑完。
        Console.WriteLine("scenario: pause-task");
        var start = await Send(Methods.StartTask, new System.Text.Json.Nodes.JsonObject { ["taskId"] = "capture.longrun" });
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




