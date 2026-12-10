using XingYuan.Core;
using XingYuan.Core.Capture;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Input;
using XingYuan.Core.Logging;
using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;

// 第 21 组断言（M2 收口）：静止画面「确认心跳」把“帧还新不新”与“画面内容变没变”拆成两件事。
// 这里守的是行为契约，不是实现细节：心跳能让静止画面重新可读可点，但绝不能让“点击之后采到的帧”
// 这道确认闸失去意义（那是 1-4 深审修的坑，一次退步就会整局漏捡）。
internal static class FrameConfirmAssertions
{
    public static void Run(Action<bool, string> check)
    {
        Thresholds(check);
        Decision(check);
        StaticScreen(check);
        PickupGate(check);
        // 第 26 组（1-13）：M2 遗留三条判据。挂在这里而不是 Program.cs——那个文件正被另一条线的改动占用，
        // 本批不想把别人的未提交改动搅进同一次提交；语义上也同属“帧确认 / 点击确认”这一族。
        M2SemanticsAssertions.Run(check);
    }

    private static void Thresholds(Action<bool, string> check)
    {
        check(Math.Abs(FrameConfirm.IntervalMs - 200) < 1e-9, $"确认心跳间隔 200ms：实际 {FrameConfirm.IntervalMs}");
        // 心跳必须明显紧于任务侧 400ms 新鲜度门槛，否则“确认”自己就会断续。
        check(FrameConfirm.IntervalMs * 2 <= 400, "心跳间隔的两倍仍不超过读帧门槛（不会自己断供）");
    }

    /// <summary>纯函数逐条过：任何一条前提不满足都不许打点（否则会把采集卡死伪装成画面静止）。</summary>
    private static void Decision(Action<bool, string> check)
    {
        var now = Clock.NowTicks();
        var stale = now - Clock.MsToTicks(500);

        check(FrameConfirm.ShouldConfirm(stale, now, paused: false, sourceHealthy: true, geometryChanged: false), "前提全满足 → 打点");
        check(!FrameConfirm.ShouldConfirm(0, now, paused: false, sourceHealthy: true, geometryChanged: false), "一帧都没有 → 不打点");
        check(!FrameConfirm.ShouldConfirm(stale, now, paused: true, sourceHealthy: true, geometryChanged: false), "已暂停 → 不打点");
        check(!FrameConfirm.ShouldConfirm(stale, now, paused: false, sourceHealthy: false, geometryChanged: false), "采集不健康 → 不打点");
        check(!FrameConfirm.ShouldConfirm(stale, now, paused: false, sourceHealthy: true, geometryChanged: true), "客户区挪了/改了尺寸 → 不打点");
        check(!FrameConfirm.ShouldConfirm(now - Clock.MsToTicks(50), now, paused: false, sourceHealthy: true, geometryChanged: false), "距上次出帧不足 200ms → 不打点（沿用新帧）");
        check(FrameConfirm.ShouldConfirm(now - Clock.MsToTicks(50), now, paused: false, sourceHealthy: true, geometryChanged: false, intervalMs: 10), "间隔可配置（10ms 时同样成立）");
    }

    /// <summary>静止画面：内容时间戳很旧、确认很新 —— 能读帧，但帧本身没变。</summary>
    private static void StaticScreen(Action<bool, string> check)
    {
        using var source = new StaleFrameSource();
        var log = new AgentLog(Path.Combine(Path.GetTempPath(), "xingyuan-test-logs"), "test", recentLimit: 50, toConsole: false);
        var store = new JsonlRunStore(Path.Combine(Path.GetTempPath(), "xingyuan-test-runs"));
        var input = new InputArbiter(new FakeInput());
        var ctx = new TaskContext("run-confirm", source, input, store, log, () => PositionSnapshot.Unknown);

        source.PublishStale(2000);
        check(source.FrameConfirmAgeMs >= 1500, $"发布即确认沿用内容时间戳：确认龄 {source.FrameConfirmAgeMs:F0}ms");

        using (var blind = ctx.TryFrame())
        {
            check(blind is null, "画面静止 2 秒且无心跳 → 读不到帧（旧的失明语义，任务当暂停）");
        }

        source.ConfirmLatest();
        check(source.FrameConfirmAgeMs < 50, $"心跳后确认龄归零：{source.FrameConfirmAgeMs:F0}ms");

        var contentTicks = source.ContentTicks;
        var sequence = source.Sequence;
        using var frame = ctx.TryFrame();
        check(frame is not null, "心跳确认后静止画面照样能读帧（这就是本批要修的那件事）");
        if (frame is null) return;

        // 安全边界二：心跳只推进“确认时刻”，绝不改内容时间戳与序列号。
        check(frame.Lease.Meta.TimestampTicks == contentTicks, "心跳不改 Meta.TimestampTicks（点击后确认闸/录制去重/序列去重全靠它）");
        check(frame.Lease.Meta.Sequence == sequence, $"心跳不推进序列号：{frame.Lease.Meta.Sequence} vs {sequence}");
        check(source.Published == 1, $"心跳不发布新帧（帧计数仍 {source.Published}）");
        check(source.Snapshot().TotalFrames == 1, "心跳不增 TotalFrames（诊断口径不被污染）");

        // 采集真断时行为必须和改前一致：没有确认 → 读不到帧。
        source.PublishStale(3000);
        using (var dead = ctx.TryFrame())
        {
            check(dead is null, "采集卡死（内容与确认都停在 3 秒前）→ 照旧读不到帧，不被伪装成静止");
        }
    }

    /// <summary>
    /// 关键回归：拾取环的“点击之后必须看到点击之后采到的帧”这道闸不能认心跳帧。
    /// 心跳会让一堆旧帧永远显得“很新鲜”，一旦闸门改看确认龄，点完就记 unconfirmed、整件东西漏捡。
    /// </summary>
    private static void PickupGate(Action<bool, string> check)
    {
        var set = PickupFixtures.BuildSet();
        using var pool = new FramePool(4);
        var runner = new PickupRunner(set, PickupFixtures.Band, limits: new PickupLimits(MaxClicks: 3, MaxRounds: 20));

        // 点击发生前 0.5 秒采到的那帧：超过 ConfirmSettleMs(50) 之外，理应不足以当“点击之后的画面”。
        var clickTicks = Clock.NowTicks() - Clock.MsToTicks(500);
        var before = PickupFixtures.FrameAt(pool, clickTicks, (0, "loot.core"));
        var clicked = runner.Tick(before, _ => { });
        check(clicked.Kind == PickupKind.Clicked, $"先点中一行：{clicked.Kind}/{clicked.Reason}");

        // 心跳把“确认”刷新到此刻，但这帧的内容时间戳还是点击前的。
        pool.ConfirmLatest();
        check(pool.ConfirmAgeMs < 50, $"心跳确认龄归零：{pool.ConfirmAgeMs:F0}ms");

        var tick = runner.Tick(before, _ => check(false, "确认阶段不该再点"));
        check(tick.Kind == PickupKind.Idle && tick.Reason == PickupReasons.WaitingFrame,
            $"心跳帧顶替不了“点击之后的帧”：{tick.Kind}/{tick.Reason}");
        check(runner.Clicks == 1 && runner.Rounds == 2, $"轮次与点击数如实记账：clicks={runner.Clicks} rounds={runner.Rounds}");
    }
}

/// <summary>
/// 只会发布“内容很旧”的帧的采集源：模拟 WGC 在静止画面上不出新帧的真实情况。
/// 用真实 <see cref="FramePool"/> 而不是自己记账，断言才落在真正被任务读取的那条路径上。
/// </summary>
internal sealed class StaleFrameSource : IFrameSource
{
    private const int Width = 320;
    private const int Height = 180;
    private const int Stride = Width * 3;

    private readonly FramePool _pool = new(3);
    private long _published;

    public CaptureMode Mode => CaptureMode.BitBlt;
    public RectI ClientRect { get; } = new(0, 0, Width, Height);
    public CaptureOptions Options { get; private set; } = new();
    public bool IsRunning => true;
    public double FrameConfirmAgeMs => _pool.ConfirmAgeMs;

    /// <summary>最近一次发布帧的内容时间戳。</summary>
    public long ContentTicks { get; private set; } = Clock.NowTicks();

    /// <summary>已发布帧数（心跳绝不增加它）。</summary>
    public long Published => Interlocked.Read(ref _published);

    /// <summary>最新帧的序列号。</summary>
    public int Sequence { get; private set; }

    /// <summary>发布一帧“内容时间戳 = 现在 − ageMs”的画面：画面静止了很久的样子。</summary>
    public void PublishStale(double ageMs)
    {
        var buffer = _pool.Rent(Stride * Height) ?? throw new InvalidOperationException("帧池耗尽");
        Array.Clear(buffer.Pixels, 0, Stride * Height);
        ContentTicks = Clock.NowTicks() - Clock.MsToTicks(ageMs);
        _pool.Publish(buffer, new FrameMeta(0, ContentTicks, ClientRect, Width, Height, Stride, PixelFormat.Bgr24));
        Interlocked.Increment(ref _published);
        if (_pool.TryGetLatest(out var lease))
        {
            Sequence = lease.Meta.Sequence;
            lease.Dispose();
        }
    }

    /// <summary>打一次确认心跳（等价于采集线程在画面没变时做的动作）。</summary>
    public void ConfirmLatest() => _pool.ConfirmLatest();

    public bool TryStart(nint windowHandle, CaptureOptions options, out CaptureFailure failure)
    {
        Options = options;
        failure = CaptureFailure.None;
        return true;
    }

    public bool ApplyOptions(CaptureOptions options)
    {
        Options = options;
        return true;
    }

    /// <summary>本组断言只测“确认/内容两件事分开记账”，暂停语义由纯函数那条覆盖。</summary>
    public void SetPaused(bool paused) { }

    public void Stop() { }

    public bool TryGetLatest(out FrameLease frame) => _pool.TryGetLatest(out frame);

    public CaptureStats Snapshot()
        => new(0, Published, _pool.DroppedFrames, _pool.ConfirmAgeMs, 0, CaptureMode.BitBlt, CaptureFailure.None);

    public void Dispose() => _pool.Dispose();
}
