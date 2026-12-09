using XingYuan.Core;
using XingYuan.Core.Capture;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

// 第 17 组 Core 断言：几何硬校验 / 帧健康白闪判据 / 中断闸门 / 观察会话 / 锚点加载。
// 全部是纯逻辑，不起窗口、不碰真实输入，跑起来是毫秒级。
// 独立成文件是为了让 ObserveScenarios.cs 只剩两个真起窗口的集成场景（各自 ≤300 行）。

internal static class SceneGateAssertions
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        void Check(bool ok, string name) => check(ok, name);
        Thresholds(Check);

        // 1) 采集几何：正常窗口的边框量级要放行，错位的组合必须响亮失败。
        Check(CaptureGeometry.TryCheckContentClient(1296, 759, 1280, 720, out _),
            "窗口边框量级（1296x759 内容 / 1280x720 客户区）被放行");
        Check(!CaptureGeometry.TryCheckContentClient(1440, 1080, 1920, 1080, out var mismatch)
              && mismatch.StartsWith("content-client-mismatch", StringComparison.Ordinal),
            $"4:3 内容对 16:9 客户区被判 mismatch（{mismatch}）");
        Check(!CaptureGeometry.TryCheckContentClient(1900, 1000, 640, 360, out _),
            "内容比客户区大出一个离谱的比例时被判 mismatch");
        Check(!CaptureGeometry.TryCheckContentClient(0, 0, 640, 360, out _), "零尺寸被判非法");
        // Worker 在 Program.cs 里先设了 PerMonitorAwareV2，客户区与 ContentSize 都是物理像素，
        // 所以“正好是 125%/200% 缩放”不是合法偏差，恰恰说明 item 抓的不是这个客户区：
        // 放行它就会拿边框估出来的偏移去裁，帧与 ClientRect 不再对应，点击整体偏（评审 1-2 M1）。
        Check(!CaptureGeometry.TryCheckContentClient(1600, 900, 1280, 720, out _), "1.25 倍的内容被判 mismatch（不是 DPI 虚拟化）");
        Check(!CaptureGeometry.TryCheckContentClient(2560, 1440, 1280, 720, out _), "2 倍的内容被判 mismatch（不是 DPI 虚拟化）");

        // 1b) 帧健康的白闪判据：方差上界 1600→800 以前没有任何断言，调参与回退都发现不了。
        Check(HealthOf(255, 200, 10) == "frame-white", $"白闪过场判 frame-white（{HealthOf(255, 200, 10)}）");
        Check(HealthOf(255, 100, 8) == "ok", $"亮雪原（方差≥800）不再被误判成白闪（{HealthOf(255, 100, 8)}）");

        // 2) 中断闸门：关闸不加代次，开闸 +1，等待要么恢复要么超时，取消必须立刻生效。
        var gate = new InterruptionGate();
        Check(!gate.IsClosed && gate.Generation == 0, "初始是开着的");
        gate.Close("minimized");
        Check(gate.IsClosed && gate.Reason == "minimized" && gate.Generation == 0, "关闸记住原因且不推进代次");
        gate.Close("window-gone");
        Check(gate.Reason == "window-gone", "更具体的原因（window-gone）覆盖较粗的（minimized）");
        gate.Close("not-foreground");
        Check(gate.Reason == "window-gone", $"较粗的原因不会把更具体的覆盖回去（{gate.Reason}）");
        gate.Open();
        Check(!gate.IsClosed && gate.Generation == 1, "开闸推进代次（旧观察作废）");

        Check(await gate.WaitAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None) == InterruptionOutcome.Open,
            "开着的闸门等待立刻返回 Open");

        gate.Close("minimized");
        var reopen = Task.Run(async () =>
        {
            await Task.Delay(120);
            gate.Open();
        });
        var resumed = await gate.WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None);
        await reopen;
        Check(resumed == InterruptionOutcome.Resumed, $"等到开闸返回 Resumed（{resumed}）");

        gate.Close("not-foreground");
        var timedOut = await gate.WaitAsync(TimeSpan.FromMilliseconds(200), CancellationToken.None);
        Check(timedOut == InterruptionOutcome.TimedOut, $"等满上限返回 TimedOut（{timedOut}）");

        gate.Close("minimized");
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(100);
        var cancelled = false;
        try
        {
            await gate.WaitAsync(TimeSpan.FromSeconds(30), cts.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Check(cancelled, "Stop 取消能让中断等待立刻退出（不会卡满上限）");
        gate.Open();

        // 3) 观察会话：帧号没变就不许重算，帧号变了才推进。
        using var source = new PoolFrameSource();
        var observer = new SceneObserver(new SceneTracker(new SceneClassifier(new SceneAnchorSet())), 3);
        // 帧号由 FramePool 按发布次数递增：发布一帧就该被观察到一次，不发布就该被跳过。
        var published = source.Publish();
        var first = observer.Poll(source);
        Check(published && first.Sequence > 0,
            $"新帧触发一次观察（published={published} seq={first.Sequence} scene={first.Scene}）");
        observer.Poll(source);
        Check(observer.Observed == 1 && observer.Skipped == 1,
            $"同一帧号被跳过而不是重算（observed={observer.Observed} skipped={observer.Skipped}）");
        source.Publish();
        observer.Poll(source);
        Check(observer.Observed == 2, "帧号变化后重新观察");
        observer.Reset();
        Check(observer.Current.Scene == SceneId.Unknown, "Reset 清空迟滞结论（中断恢复后必须重认）");

        // 4) 锚点加载：缺文件 / 空锚点都必须返回明确原因，而不是静默失明。
        var missing = SceneObserver.TryCreate(Path.Combine(Path.GetTempPath(), "no-such-anchors.json"), out var missingError);
        Check(missing is null && missingError.StartsWith("anchors-missing", StringComparison.Ordinal),
            $"锚点缺失返回明确原因（{missingError}）");

        var emptyPath = Path.Combine(Path.GetTempPath(), "xy-empty-anchors.json");
        await File.WriteAllTextAsync(emptyPath, "{\"version\":1,\"grid\":[32,18],\"scenes\":[]}");
        var empty = SceneObserver.TryCreate(emptyPath, out var emptyError);
        Check(empty is null && emptyError == "anchors-empty", $"锚点为空返回 anchors-empty（{emptyError}）");
        try { File.Delete(emptyPath); } catch { /* 清理失败无所谓 */ }
    }

    /// <summary>
    /// 造一帧“a 占 (100-bPercent)%、b 占 bPercent%”的灰图，返回 <see cref="SceneHealth.IsUsable"/> 的理由。
    /// 用两段灰阶而不是纯色，才能同时落在「均值 &gt;230」和「方差在判据区间内」。
    /// </summary>
    private static string HealthOf(byte a, byte b, int bPercent)
    {
        const int width = 640;
        const int height = 360;
        using var pool = new FramePool(2);
        var buffer = pool.Rent(width * height * 3);
        if (buffer is null) return "rent-failed";

        var pixels = buffer.Pixels;
        var total = width * height;
        var split = total * (100 - bPercent) / 100;
        for (var i = 0; i < total; i++)
        {
            var v = i < split ? a : b;
            var offset = i * 3;
            pixels[offset] = v;
            pixels[offset + 1] = v;
            pixels[offset + 2] = v;
        }

        pool.Publish(buffer, new FrameMeta(0, Clock.NowTicks(), new RectI(0, 0, width, height), width, height, width * 3, PixelFormat.Bgr24));
        if (!pool.TryGetLatest(out var lease)) return "no-frame";

        using (lease)
        {
            SceneHealth.IsUsable(lease.Buffer, out var reason);
            return reason;
        }
    }

    /// <summary>
    /// 阈值校验（M2 收口 B2）：越界必须在加载时炸，锚点级阈值要真的压过场景阈值。
    /// 这两条决定了“数据写错了”和“分类器变严了”事后在日志里能不能分开看。
    /// </summary>
    private static void Thresholds(Action<bool, string> check)
    {
        void Check(bool ok, string name) => check(ok, name);
        var gray = new byte[SceneAnchorSet.GridWidth * SceneAnchorSet.GridHeight];
        SceneAnchor Anchor(double? threshold = null) => new("a", new RectI(0, 0, 32, 18), gray, null, threshold);

        bool Throws(Action action)
        {
            try { action(); return false; }
            catch (ArgumentOutOfRangeException) { return true; }
        }

        Check(Throws(() => new SceneAnchorSet().Add(SceneId.Home, Anchor(), 0.20)), "场景阈值 0.20 越界 → 加载即失败");
        Check(Throws(() => new SceneAnchorSet().Add(SceneId.Home, Anchor(1.0))), "锚点阈值 1.0 越界 → 加载即失败");
        Check(!Throws(() => new SceneAnchorSet().Add(SceneId.Home, Anchor(0.30), 0.99)), "合法端点 0.30 / 0.99 放行");

        var body = new SceneAnchor("page.body", new RectI(0, 0, 32, 18), gray, null, null);
        var skip = new SceneAnchor("ctl.skip", new RectI(0, 0, 32, 18), gray, null, 0.82);
        var set = new SceneAnchorSet().Add(SceneId.Dialog, body, 0.66).Add(SceneId.Dialog, skip, 0.66);
        Check(Math.Abs(set.ThresholdFor(SceneId.Dialog, body) - 0.66) < 1e-9, "锚点没配阈值 → 回落场景阈值 0.66");
        Check(Math.Abs(set.ThresholdFor(SceneId.Dialog, skip) - 0.82) < 1e-9, "锚点配了阈值 → 用自己的 0.82（控件比整页严）");

        // 走 JSON 也走同一道闸：坏数据不该因为换了个入口就漏过去。
        var json = $"{{\"scenes\":[{{\"id\":\"Home\",\"threshold\":0.10,\"anchors\":[{{\"name\":\"a\",\"rect\":[0,0,32,18],\"gray\":\"{Convert.ToBase64String(gray)}\"}}]}}]}}";
        Check(Throws(() => SceneAnchorSet.Parse(json)), "JSON 里阈值越界同样加载即失败");

        // “没配数据”不能被当成“配错了”：空集合仍回落到默认阈值。
        Check(Math.Abs(new SceneAnchorSet().ThresholdOf(SceneId.Home) - SceneAnchorSet.DefaultThreshold) < 1e-9, "空锚点集回落到默认阈值");
    }
}
