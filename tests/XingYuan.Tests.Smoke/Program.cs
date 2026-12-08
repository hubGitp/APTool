using System.Text;
using XingYuan.Core;
using XingYuan.Core.Capture;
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
    return await RunClientAsync(args[pipeArgIndex + 1]);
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
    pool.Publish(frame!, new FrameMeta(0, Environment.TickCount64 * 10_000, new RectI(0, 0, 1920, 1080), 1920, 1080, 1920 * 3, PixelFormat.Bgr24));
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

Console.WriteLine();
if (failures.Count == 0)
{
    Console.WriteLine("ALL PASSED");
    return 0;
}

Console.WriteLine($"{failures.Count} 项失败：{string.Join(" / ", failures)}");
return 1;

// ── 测试替身 ──

static async Task<int> RunClientAsync(string pipeName)
{
    using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
    await pipe.ConnectAsync(5000);
    Console.WriteLine($"connected to {pipeName}");

    using var cts = new CancellationTokenSource();
    _ = Task.Run(async () =>
    {
        await PipeFraming.WriteAsync(pipe, WireMessage.Command(1, Methods.StartTask, new System.Text.Json.Nodes.JsonObject { ["taskId"] = "capture.smoke" }));
        await Task.Delay(2500);
        await PipeFraming.WriteAsync(pipe, WireMessage.Command(2, Methods.QueryState));
        await Task.Delay(500);
        await PipeFraming.WriteAsync(pipe, WireMessage.Command(3, Methods.Stop));
        await Task.Delay(500);
        cts.Cancel();
    });

    try
    {
        while (!cts.IsCancellationRequested)
        {
            var message = await PipeFraming.ReadAsync(pipe, cts.Token);
            if (message is null) break;
            Console.WriteLine($"{message.Kind,-10} req={message.RequestId,-3} method={message.Method,-12} err={message.Error} data={message.Data}");
        }
    }
    catch (OperationCanceledException)
    {
    }
    catch (Exception ex)
    {
        Console.WriteLine($"read ended: {ex.Message}");
    }

    Console.WriteLine("client done");
    return 0;
}

internal sealed class FakeFrameSource : IFrameSource
{
    private readonly FramePool _pool = new(3);

    public CaptureMode Mode => CaptureMode.BitBlt;
    public RectI ClientRect { get; private set; } = new(0, 0, 1920, 1080);

    public bool TryStart(nint windowHandle, CaptureOptions options, out CaptureFailure failure)
    {
        failure = CaptureFailure.None;
        return true;
    }

    public void Stop()
    {
    }

    public void PushFrame(int width, int height, byte brightness)
    {
        var buffer = _pool.Rent(width * height * 3);
        if (buffer is null) return;
        Array.Fill(buffer.Pixels, brightness, 0, width * height * 3);
        ClientRect = new RectI(0, 0, width, height);
        _pool.Publish(buffer, new FrameMeta(0, Environment.TickCount64 * 10_000, ClientRect, width, height, width * 3, PixelFormat.Bgr24));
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
