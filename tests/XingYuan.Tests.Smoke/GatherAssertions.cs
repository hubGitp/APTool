using XingYuan.Core.Exploration;
using System.Text.Json.Nodes;
using XingYuan.Core;
using XingYuan.Core.Capture;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Input;
using XingYuan.Core.Logging;
using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;
using XingYuan.Worker.Modules;

// 2-6 断言（第 31 组：接在 2-4/2-8 之后，编号随 Program.cs 收口时统一）：采集 / 挖矿 / 砍树共用流程 —— 交互行选择、作业进度、产出确认、失败原因、半径口径。
// 全部用合成帧 + 合成坐标驱动，不依赖真机窗口：真机确认率另记在评审的“未验证”一节。
internal static class GatherAssertions
{
    public static void Run(Action<bool, string> check)
    {
        Radius(check);
        Activities(check);
        Registry(check);
        HappyPath(check);
        TargetMissing(check);
        OutOfRange(check);
        InteractionMissing(check);
        ProgressTimeout(check);
        UnchangedScene(check);
        EmptyScene(check);
        Approach(check);
        ThreeActivities(check);
    }

    private static void Radius(Action<bool, string> check)
    {
        check(Math.Abs(GatherRadius.WalkMeters - 35) < 1e-9, $"步行半径 35m：实际 {GatherRadius.WalkMeters}");
        check(Math.Abs(GatherRadius.MountMeters - 100) < 1e-9, $"骑行半径 100m：实际 {GatherRadius.MountMeters}");
        check(Math.Abs(GatherRadius.For(false) - GatherRadius.WalkMeters) < 1e-9
              && Math.Abs(GatherRadius.For(true) - GatherRadius.MountMeters) < 1e-9,
            "半径只从 GatherRadius 取（没有第二处魔法数字）");
        check(GatherRadius.ModeOf(false) == CoverageMode.Walking && GatherRadius.ModeOf(true) == CoverageMode.Riding,
            "半径口径直接引用 2-8 的 CoverageMode（步行/骑行）");
        check(Math.Abs(GatherRadius.WalkMeters - CoverageOptions.Default.WalkingRadius) < 1e-9
              && Math.Abs(GatherRadius.MountMeters - CoverageOptions.Default.RidingRadius) < 1e-9,
            "半径数值与 CoverageOptions 同源（调一处两边一起变）");
        check(Math.Abs(new GatherOptions(GatherActivity.Collect).RadiusMeters - 35) < 1e-9
              && Math.Abs(new GatherOptions(GatherActivity.Collect) { Mounted = true }.RadiusMeters - 100) < 1e-9,
            "GatherOptions.RadiusMeters 随 mounted 切换");
    }

    private static void Activities(Action<bool, string> check)
    {
        var collect = GatherActivities.DefaultTemplateId(GatherActivity.Collect);
        var mine = GatherActivities.DefaultTemplateId(GatherActivity.Mine);
        var chop = GatherActivities.DefaultTemplateId(GatherActivity.Chop);
        check(collect == "gather.herb" && mine == "gather.ore" && chop == "gather.wood",
            $"三种活动的模板 id：{collect}/{mine}/{chop}");
        check(new[] { collect, mine, chop }.Distinct().Count() == 3, "三种活动的模板 id 互不相同");
        check(new GatherOptions(GatherActivity.Mine).MinScore is null, "默认不覆盖模板阈值（用模板集自带阈值）");

        check(GatherActivities.TryParse("mine", out var parsed) && parsed == GatherActivity.Mine, "activity=mine 可解析");
        check(GatherActivities.TryParse("砍树", out var zh) && zh == GatherActivity.Chop, "activity=砍树 可解析");
        check(GatherActivities.TryParse("gather", out var g) && g == GatherActivity.Collect, "activity=gather 归到采集");
        check(!GatherActivities.TryParse("nope", out _), "activity 拼错被拒（不默默按采集跑）");
        check(!GatherActivities.TryParse(null, out _), "activity 为空被拒");
        check(GatherActivities.Describe(GatherActivity.Mine) == "挖矿", "活动中文名");
    }

    /// <summary>
    /// 注册表 + JSON 参数建图：这是“加任务 = 加一行注册”这条契约的唯一门禁。
    /// 模块文件由冒烟工程按源码引入（见 csproj 注释），所以这里测的就是 Worker 里发出去的那份代码。
    /// </summary>
    private static void Registry(Action<bool, string> check)
    {
        var catalog = new TaskCatalog();
        catalog.Add(new GatherModule());
        catalog.Add(new CombatModule());
        check(catalog.Contains(GatherModule.TaskId) && catalog.Contains(CombatModule.TaskId),
            $"两个任务都能注册：{string.Join(",", catalog.Ids)}");
        check(!catalog.SupportsResume(GatherModule.TaskId) && !catalog.SupportsResume(CombatModule.TaskId),
            "采集与战斗都声明不可续跑（实时动作）");

        var duplicated = false;
        try
        {
            catalog.Add(new GatherModule());
        }
        catch (InvalidOperationException)
        {
            duplicated = true;
        }

        check(duplicated, "重复 id 注册直接报错（不静默覆盖）");

        var args = JsonNode.Parse("""{"activity":"mine","node":"120.5,-30.25","nodeId":"ore-3","mounted":"true"}""");
        var built = catalog.TryBuild(GatherModule.TaskId, ProtoContext.Create(), args, out var graph);
        check(built && graph.Id == GatherModule.TaskId, "按 id 建图成功");
        check(graph.Category == TaskCategory.OneTime, $"采集是独立任务：{graph.Category}");
        check(graph.Root is SequenceNode { Children.Count: 1 } root && root.Children[0].Id == "gather.loop",
            $"图的根是单节点序列：{(graph.Root as SequenceNode)?.Children.Count}");
        check(graph.Options?.Resume == ResumePolicy.NotResumable, "图选项里的续跑声明与模块一致");

        var action = (ActionNode)((SequenceNode)graph.Root).Children[0];
        check(action.Timeout is { } step && Math.Abs(step.TotalSeconds - 180) < 1e-6,
            $"步超时来自参数默认值：{action.Timeout}");
        check(!catalog.TryBuild("gather.nope", ProtoContext.Create(), null, out _), "未注册 id 不被兜底成别的任务");

        // 参数错要在参数层就固定下来（activity / node 都是硬约定），别跑起来才说。
        var badActivity = GatherArgs.Parse(JsonNode.Parse("""{"activity":"fishing"}"""));
        check(!badActivity.ActivityValid, "activity 拼错在参数层就被标记为无效");
        var badNode = GatherArgs.Parse(JsonNode.Parse("""{"node":"12"}"""));
        check(!badNode.NodeValid && badNode.Target is null, "node 只写一个数就被判为非法坐标");
        var goodNode = GatherArgs.Parse(JsonNode.Parse("""{"node":"1.5,-2"}"""));
        check(goodNode.Target is { } target
              && Math.Abs(target.Position.X - 1.5) < 1e-9 && Math.Abs(target.Position.Y + 2) < 1e-9,
            $"node 坐标解析：{goodNode.Target?.Position}");
        var mountedArgs = GatherArgs.Parse(args);
        check(Math.Abs(mountedArgs.Options.RadiusMeters - 100) < 1e-9, "mounted=true 走 100m 口径");
    }

    private static void HappyPath(Action<bool, string> check)
    {
        using var fx = new GatherFixture();
        var node = new GatherTarget("n1", new Vec2(100, 100));
        var job = new GatherJob(fx.Templates, node);
        var here = new Vec2(100, 98);

        var before = fx.Frame(0, (2, fx.CollectTemplate));
        var interact = job.Tick(before, here, At(0));
        check(interact.Stage == GatherStage.Interact && interact.ShouldInteract,
            $"到位且有交互行 → 按交互：{interact.Stage}/{interact.Reason}");
        check(interact.Target is { } row && row.RowIndex == 2 && row.TemplateId == fx.CollectTemplate,
            $"交互行选自条带：{interact.Target}");
        check(Math.Abs(interact.DistanceMeters - 2) < 1e-9, $"距离 = 2.0m：{interact.DistanceMeters:F2}");

        var after = fx.Frame(1, (4, "loot.drop"));
        var done = job.Tick(after, here, At(200));
        check(done.Finished && done.Succeeded, $"作业走完 + 掉落确认 → 成功：{done.Stage}/{done.Reason}");
        check(done.Reason == PickupReasons.LootGrew, $"确认理由沿用 1-4 口径：{done.Reason}");
        check(job.Interacts == 1 && job.Confirmed == 1 && job.Unconfirmed == 0,
            $"计数 interacts={job.Interacts} confirmed={job.Confirmed} unconfirmed={job.Unconfirmed}");
        check(job.Summary.Contains("interacts=1", StringComparison.Ordinal)
              && job.Summary.Contains("confirmed=1", StringComparison.Ordinal),
            $"汇总可解析：{job.Summary}");
    }

    private static void TargetMissing(Action<bool, string> check)
    {
        using var fx = new GatherFixture();
        var job = new GatherJob(fx.Templates, target: null);
        var frame = fx.Frame(0, (2, fx.CollectTemplate));
        var tick = job.Tick(frame, Vec2.Zero, At(0));
        check(tick.Finished && !tick.Succeeded, "没有采集点就不算完成");
        check(tick.Failure == GatherReasons.TargetMissing, $"失败原因 = target-missing：{tick.Failure}");
        check(job.Tick(frame, Vec2.Zero, At(500)) == tick, "失败后再推进也不改结论（幂等）");
    }

    private static void OutOfRange(Action<bool, string> check)
    {
        using var fx = new GatherFixture();
        var node = new GatherTarget("n", new Vec2(0, 0));
        var frame = fx.Frame(0, (2, fx.CollectTemplate));

        var walkEdge = new GatherJob(fx.Templates, node);
        var at35 = walkEdge.Tick(frame, new Vec2(35, 0), At(0));
        check(!at35.Finished && at35.Stage == GatherStage.Approach, $"步行 35.0m 恰好可达：{at35.Stage}/{at35.Reason}");

        var walkOver = new GatherJob(fx.Templates, node);
        var atOver = walkOver.Tick(frame, new Vec2(35.01, 0), At(0));
        check(atOver.Failure == GatherReasons.OutOfRange, $"步行 35.01m → out-of-range：{atOver.Failure}");

        var walkFar = new GatherJob(fx.Templates, node);
        check(walkFar.Tick(frame, new Vec2(60, 0), At(0)).Failure == GatherReasons.OutOfRange,
            "步行走不到 60m 的点（骑行才到）");

        var mounted = new GatherOptions(GatherActivity.Collect) { Mounted = true };
        var mountEdge = new GatherJob(fx.Templates, node, mounted);
        var at100 = mountEdge.Tick(frame, new Vec2(100, 0), At(0));
        check(!at100.Finished && at100.Stage == GatherStage.Approach, $"骑行 100.0m 恰好可达：{at100.Stage}/{at100.Reason}");

        var mountOver = new GatherJob(fx.Templates, node, mounted);
        check(mountOver.Tick(frame, new Vec2(100.01, 0), At(0)).Failure == GatherReasons.OutOfRange,
            "骑行 100.01m → out-of-range");
    }

    private static void InteractionMissing(Action<bool, string> check)
    {
        using var fx = new GatherFixture();
        var node = new GatherTarget("n", new Vec2(10, 10));

        var direct = new GatherJob(fx.Templates, node);
        var empty = fx.Frame(0);
        var tick = direct.Tick(empty, new Vec2(10, 12), At(0));
        check(tick.Failure == GatherReasons.InteractionMissing, $"到位但交互行不在 → interaction-missing：{tick.Failure}");

        // 一路走过去、行在半路消失：同样必须是 interaction-missing，不能“到了就按”或“默默成功”。
        var vanishing = new GatherJob(fx.Templates, node);
        var seen = fx.Frame(0, (1, fx.CollectTemplate));
        var approach = vanishing.Tick(seen, new Vec2(40, 10), At(0));
        check(approach.Stage == GatherStage.Approach, $"30m 外先发走路意图：{approach.Stage}/{approach.Reason}");
        var gone = fx.Frame(0);
        var arrived = vanishing.Tick(gone, new Vec2(10, 11), At(1000));
        check(arrived.Failure == GatherReasons.InteractionMissing, $"交互行半路消失 → interaction-missing：{arrived.Failure}");
        check(vanishing.Interacts == 0, "没有交互行就不许按：interacts=0");
    }

    private static void ProgressTimeout(Action<bool, string> check)
    {
        using var fx = new GatherFixture();
        var node = new GatherTarget("n", new Vec2(0, 0));
        var options = new GatherOptions(GatherActivity.Collect) { ProgressTimeoutMs = 1000, ConfirmTimeoutMs = 1000 };
        var job = new GatherJob(fx.Templates, node, options);
        var here = new Vec2(0, 2);

        var before = fx.Frame(0, (0, fx.CollectTemplate));
        check(job.Tick(before, here, At(0)).ShouldInteract, "先按交互");

        var p1 = fx.Frame(1, (0, fx.CollectTemplate));
        var running = job.Tick(p1, here, At(200));
        check(running.Stage == GatherStage.Progress && running.Reason == GatherReasons.ProgressRunning,
            $"进度在走：{running.Stage}/{running.Reason}");
        check(job.ProgressChanges >= 1, $"作业进度读到变化：{job.ProgressChanges}");

        var p2 = fx.Frame(2, (0, fx.CollectTemplate));
        var stalled = job.Tick(p2, here, At(1500));
        check(stalled.Failure == GatherReasons.ProgressTimeout, $"进度走不完 → progress-timeout：{stalled.Failure}");
        check(!stalled.Succeeded, "进度超时不算成功");
    }

    private static void UnchangedScene(Action<bool, string> check)
    {
        using var fx = new GatherFixture();
        var node = new GatherTarget("n", new Vec2(0, 0));
        var job = new GatherJob(fx.Templates, node);
        var here = new Vec2(0, 2);

        var before = fx.Frame(0, (0, fx.CollectTemplate));
        check(job.Tick(before, here, At(0)).ShouldInteract, "先按交互");

        // 同一帧再来一次：画面没变 = 交互没生效（1-4 的 confirm-failed 口径），不是“还在采”。
        var same = fx.Frame(0, (0, fx.CollectTemplate));
        var tick = job.Tick(same, here, At(600));
        check(tick.Failure == PickupReasons.ConfirmFailed, $"画面没变 → confirm-failed：{tick.Failure}");
        check(job.Unconfirmed == 1 && job.Confirmed == 0, $"记 Unconfirmed 而不是成功：{job.Unconfirmed}/{job.Confirmed}");
        check(!tick.Succeeded, "Unconfirmed 不会被当成成功");
    }

    private static void EmptyScene(Action<bool, string> check)
    {
        using var fx = new GatherFixture();
        var node = new GatherTarget("n", new Vec2(0, 0));
        var job = new GatherJob(fx.Templates, node);
        var here = new Vec2(0, 2);

        var before = fx.Frame(0, (0, fx.CollectTemplate));
        job.Tick(before, here, At(0));

        var blank = fx.Frame(0);
        var tick = job.Tick(blank, here, At(200));
        check(tick.Failure == PickupReasons.ConfirmFailed, $"空场景 = Unconfirmed（confirm-failed）：{tick.Failure}");
        check(job.Unconfirmed == 1 && !job.Succeeded, $"空场景不是成功：unconfirmed={job.Unconfirmed} succeeded={job.Succeeded}");
        check(tick.Reason == PickupReasons.ConfirmFailed, $"理由沿用 1-4：{tick.Reason}");
    }

    private static void Approach(Action<bool, string> check)
    {
        using var fx = new GatherFixture();
        var node = new GatherTarget("n", new Vec2(50, 50));
        var job = new GatherJob(fx.Templates, node);
        var frame = fx.Frame(0, (3, fx.CollectTemplate));

        var tick = job.Tick(frame, new Vec2(30, 50), At(0));
        check(tick.Stage == GatherStage.Approach && tick.ApproachTo == node.Position,
            $"只发走路意图，不碰输入：{tick.Stage}/{tick.ApproachTo}");
        check(!tick.ShouldInteract && job.Interacts == 0, "还没到位绝不按交互");

        var arrived = job.Tick(frame, new Vec2(49, 50), At(5000));
        check(arrived.Stage == GatherStage.Interact && arrived.ShouldInteract, $"到位后才按交互：{arrived.Stage}");
    }

    private static void ThreeActivities(Action<bool, string> check)
    {
        using var fx = new GatherFixture();
        var node = new GatherTarget("n", new Vec2(0, 0));
        var here = new Vec2(0, 1);
        foreach (var activity in new[] { GatherActivity.Collect, GatherActivity.Mine, GatherActivity.Chop })
        {
            var template = GatherActivities.DefaultTemplateId(activity);
            var job = new GatherJob(fx.Templates, node, new GatherOptions(activity));
            var before = fx.Frame(0, (1, template));
            var interact = job.Tick(before, here, At(0));
            check(interact.ShouldInteract, $"{GatherActivities.Describe(activity)}按交互：{interact.Stage}/{interact.Reason}");
            var after = fx.Frame(1, (5, "loot.drop"));
            var done = job.Tick(after, here, At(300));
            check(done.Succeeded, $"{GatherActivities.Describe(activity)}走完流程即成功：{done.Stage}/{done.Reason}");
        }
    }

    private static long At(double ms) => TimeSpan.TicksPerSecond * 10 + Clock.MsToTicks(ms);

    /// <summary>
    /// 合成素材：3 类采集模板 + 1 类掉落图标。图标不是“画得像真机”，而是“互相不相似”——
    /// 这样交互行扫描才是确定的，真机模板要等截图后按同一流程补标。
    /// 另外提供“进度窗”填充：作业进度只认这块区域的像素差分，不读 OCR。
    /// </summary>
    private sealed class GatherFixture : IDisposable
    {
        private const int Width = 1920;
        private const int Height = 1080;
        private const int Stride = Width * 3;
        private static readonly InteractionBand Band = InteractionBand.Default;
        private static readonly RectI ProgressRoi = new(760, 986, 400, 24);
        private static readonly string[] Icons =
        {
            GatherActivities.CollectTemplate, GatherActivities.MineTemplate, GatherActivities.ChopTemplate, "loot.drop",
        };

        private readonly FramePool _pool = new(6);

        public GatherFixture()
        {
            var set = new InteractTemplateSet()
                .SetBand(Band)
                .SetSource("synthetic-gather")
                .SetThreshold(InteractTemplateSet.DefaultThreshold);
            foreach (var id in Icons)
            {
                using var pool = new FramePool(2);
                var frame = Render(pool, 0, (0, id));
                set.Add(new InteractTemplate(id, SceneAnchorSet.SampleGrid(frame, Band.RowRect(0))));
            }

            Templates = set;
        }

        public InteractTemplateSet Templates { get; }

        public string CollectTemplate => GatherActivities.CollectTemplate;

        public FrameBuffer Frame(int progress, params (int Row, string Icon)[] icons) => Render(_pool, progress, icons);

        private static FrameBuffer Render(FramePool pool, int progress, params (int Row, string Icon)[] icons)
        {
            var buffer = pool.Rent(Stride * Height) ?? throw new InvalidOperationException("帧池耗尽");
            Array.Clear(buffer.Pixels, 0, Stride * Height);
            foreach (var (row, icon) in icons) Draw(buffer, Band.RowRect(row), icon);
            if (progress > 0) Fill(buffer, ProgressRoi, (byte)Math.Min(255, progress * 32));
            pool.Publish(buffer, new FrameMeta(
                0, Clock.NowTicks(), new RectI(0, 0, Width, Height), Width, Height, Stride, PixelFormat.Bgr24));
            return buffer;
        }

        /// <summary>参考矩形内画一类图标：随机序列只按 id 播种，所以同一类换行后逐像素相同。</summary>
        private static void Draw(FrameBuffer buffer, RectI rect, string icon)
        {
            var random = new Random(Seed(icon));
            for (var y = rect.Y; y < rect.Y + rect.Height; y++)
            {
                var rowOffset = y * Stride + rect.X * 3;
                for (var x = 0; x < rect.Width; x++)
                {
                    var value = (byte)random.Next(0, 256);
                    var offset = rowOffset + x * 3;
                    buffer.Pixels[offset] = value;
                    buffer.Pixels[offset + 1] = value;
                    buffer.Pixels[offset + 2] = value;
                }
            }
        }

        private static void Fill(FrameBuffer buffer, RectI rect, byte value)
        {
            for (var y = rect.Y; y < rect.Y + rect.Height; y++)
            {
                var rowOffset = y * Stride + rect.X * 3;
                for (var x = 0; x < rect.Width; x++)
                {
                    var offset = rowOffset + x * 3;
                    buffer.Pixels[offset] = value;
                    buffer.Pixels[offset + 1] = value;
                    buffer.Pixels[offset + 2] = value;
                }
            }
        }

        private static int Seed(string id)
        {
            var hash = 17;
            foreach (var c in id) hash = unchecked(hash * 31 + c);
            return hash & 0x7FFFFFFF;
        }

        public void Dispose() => _pool.Dispose();
    }
}

/// <summary>
/// 建图用的最小 TaskContext：<c>Build</c> 不读帧也不发输入（契约写在 ITaskModule 上），
/// 这里只把构造参数凑齐，不伪造采集/输入行为。
/// </summary>
internal static class ProtoContext
{
    public static TaskContext Create()
    {
        var log = new AgentLog(Path.Combine(Path.GetTempPath(), "xingyuan-p2e-logs"), "test", recentLimit: 20, toConsole: false);
        var store = new JsonlRunStore(Path.Combine(Path.GetTempPath(), "xingyuan-p2e-runs"));
        return new TaskContext(
            "run-p2e-build",
            new ProtoFrameSource(),
            new InputArbiter(new ProtoInput()),
            store,
            log,
            () => PositionSnapshot.Unknown);
    }
}

/// <summary>永不发帧的采集源：建图与决策表都不需要帧。</summary>
internal sealed class ProtoFrameSource : IFrameSource
{
    public CaptureMode Mode => CaptureMode.BitBlt;
    public bool IsRunning => false;
    public CaptureOptions Options { get; } = new();
    public double FrameConfirmAgeMs => double.PositiveInfinity;
    public RectI ClientRect => new(0, 0, 1920, 1080);

    public bool TryStart(nint windowHandle, CaptureOptions options, out CaptureFailure failure)
    {
        failure = CaptureFailure.WindowNotFound;
        return false;
    }

    public bool ApplyOptions(CaptureOptions options) => false;
    public void SetPaused(bool paused) { }
    public void Stop() { }

    public bool TryGetLatest(out FrameLease frame)
    {
        frame = default;
        return false;
    }

    public CaptureStats Snapshot() => CaptureStats.Empty;
    public void Dispose() { }
}

/// <summary>记下“有没有人发过输入”的假后端：本批的模块都不该发键，用来守这条。</summary>
internal sealed class ProtoInput : IInputBackend
{
    public int Actions { get; private set; }
    public string Name => "proto";
    public InputCapabilities Capabilities => InputCapabilities.KeyPress;
    public void KeyDown(int virtualKey) => Actions++;
    public void KeyUp(int virtualKey) => Actions++;
    public void MouseMove(int x, int y) => Actions++;
    public void MouseDown(InputButton button) => Actions++;
    public void MouseUp(InputButton button) => Actions++;
    public void Scroll(int clicks) => Actions++;
    public void ReleaseAll() { }
    public void Dispose() { }
}
