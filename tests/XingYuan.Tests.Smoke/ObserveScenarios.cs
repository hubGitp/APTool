using System.Diagnostics;
using System.Text.Json.Nodes;
using XingYuan.Core;
using XingYuan.Core.Capture;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;
using XingYuan.Core.Ipc;
using XingYuan.Core.Tasks;
using XingYuan.Core.Vision;

// 1-2 的两个门禁场景 + 第 17 组 Core 断言。独立成文件，Program.cs 只留一行分派：
// 那个文件已经两千多行，再往里堆就等于放弃“看得懂”。
// 桌面尺寸 / 窗口操作 / 可控帧号的假采集源在 TestDesktop.cs。
internal static class ObserveScenarios
{
    /// <summary>
    /// 0-7 遗留专项：WGC 每启停一轮句柄 +240 是旧版本的数据（那时的 Cleanup 还没逐对象释放）。
    /// 这一步先测再决定修不修：测不出来就只留门禁，不为了“完成一项”去改已经正确的释放代码。
    /// 启停走 SetConfig 的换模式路径（等价于拆源→重建），10 轮后看 Worker 进程句柄数。
    /// </summary>
    internal static async Task CaptureLeakAsync(ScenarioIo io)
    {
        Task<WireMessage?> Send(string method, JsonNode? data = null, int timeoutMs = 5000)
            => io.SendAsync(method, data, timeoutMs);

        void Check(bool ok, string name) => io.Check(ok, name);
        string Text(JsonNode? data, string key) => ScenarioIo.Text(data, key);

        using var window = new TestWindow(640, 360);
        Console.WriteLine($"scenario: capture.leak  test window=0x{window.Handle:X} client={window.ClientWidth}x{window.ClientHeight}");

        var start = await Send(Methods.StartTask, new JsonObject
        {
            ["taskId"] = "capture.smoke",
            ["hwnd"] = $"0x{window.Handle:X}",
            ["captureMode"] = "Wgc",
            ["targetFps"] = 15,
        });
        Check(start?.Error is null, $"启动采集（{start?.Error}）");
        await Task.Delay(1500);

        var pid = io.WorkerPid?.Invoke() ?? 0;
        if (pid == 0)
        {
            Check(false, "拿不到 Worker pid（Hello 里应有 pid）");
            await Send(Methods.Stop);
            return;
        }

        int Handles()
        {
            using var proc = Process.GetProcessById(pid);
            return proc.HandleCount;
        }

        // 先空转一轮，把“第一次建 WGC 设备/帧池”这类一次性开销排除在基线之外。
        await Send(Methods.SetConfig, new JsonObject { ["captureMode"] = "BitBlt" });
        await Task.Delay(600);
        await Send(Methods.SetConfig, new JsonObject { ["captureMode"] = "Wgc" });
        await Task.Delay(800);

        var baseline = Handles();
        Console.WriteLine($"  基线句柄 {baseline}（pid={pid}）");

        var perRound = new List<int>();
        var roundFailures = 0;
        for (var round = 1; round <= 10; round++)
        {
            // 先记帧源代次：换一次模式就等于拆源→重建，一代 = 一次 Swap。
            // 光看句柄数不够——如果 SetConfig 每轮都失败，源一直是 WGC、“原地热更”不重建任何东西，
            // 句柄增长≈0 也会让这条场景全绿，但实际上一个泄漏点都没测到（评审 1-2 第 5 条）。
            var genBefore = ScenarioIo.Int((await Send(Methods.QueryState))?.Data, "frameSourceGeneration");
            var toBit = await Send(Methods.SetConfig, new JsonObject { ["captureMode"] = "BitBlt" });
            await Task.Delay(600);
            var back = await Send(Methods.SetConfig, new JsonObject { ["captureMode"] = "Wgc" });
            await Task.Delay(600);
            var stateNow = await Send(Methods.QueryState);
            var genAfter = ScenarioIo.Int(stateNow?.Data, "frameSourceGeneration");

            var now = Handles();
            perRound.Add(now - baseline);
            // 一次“换模式”= 拆旧源（Swap）+ 建新源（Swap）：两轮换模式至少推进 2 代。
            // 不写死具体代数：那是 CaptureController 的实现细节，这里只要求“重建确实发生了”。
            var rebuilt = toBit?.Error is null && back?.Error is null && genAfter - genBefore >= 2;
            if (!rebuilt)
            {
                roundFailures++;
            }

            Console.WriteLine($"  第 {round} 轮：{now - baseline:+#;-#;0}（BitBlt={toBit?.Error ?? "ok"} Wgc={back?.Error ?? "ok"} 代次 {genBefore}→{genAfter}）");
        }

        var after = Handles();
        var growth = after - baseline;
        var worst = perRound.Count == 0 ? 0 : perRound.Max();
        Console.WriteLine($"  10 轮后 {after}（{growth:+#;-#;0}，单轮最大 {worst:+#;-#;0}）");
        Check(roundFailures == 0, $"10 轮都真的完成了换源重建（失败 {roundFailures} 次）");
        // 上限放到 +100 而不是 +50：WGC 的 WinRT 对象（item / frame pool / texture）原生句柄要等 GC 才放，
        // 10 轮里的绝对句柄数是“阶梯”而不是直线（实测 0 / +23 / +44 都出现过）。
        // 真泄漏是每轮 +15 的线性增长（10 轮 +150），+100 一样能挡住；再加上面那条“重建真的发生了”的断言，
        // 这条门禁的判定靠的是“斜率 + 重建次数”，不是靠一个卡得很紧的绝对值。
        Check(growth <= 100, $"10 轮启停句柄增长 ≤ 基线+100（实际 {growth:+#;-#;0}）");

        var state = await Send(Methods.QueryState);
        Check(Text(state?.Data, "captureMode") == "Wgc", $"最后一轮仍回到 WGC（{Text(state?.Data, "captureMode")}）");
        Check(await Send(Methods.CapturePreview) is { Error: null }, "句柄压力后仍能出帧");

        await Send(Methods.Stop);
        await Task.Delay(500);
    }

    /// <summary>
    /// "8 小时挂机不误点"的自动化验收：任务跑着 → 最小化 → 任务等住且不误点 → 还原 → 任务自己接着跑完。
    /// 需要空闲桌面（会真的最小化/还原一个测试窗口，并抢一次前台）。
    /// </summary>
    internal static async Task InterruptionMinimizeAsync(ScenarioIo io)
    {
        // 这条场景会最小化/还原窗口并抢前台：一旦某步抛异常，要留下可读的原因而不是进程直接消失。
        try
        {
            await InterruptionMinimizeCoreAsync(io);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  场景异常：{ex.GetType().Name}: {ex.Message}");
            Console.WriteLine(ex.StackTrace);
            io.Check(false, $"interruption.minimize 未抛异常（{ex.GetType().Name}）");
        }
    }

    private static async Task InterruptionMinimizeCoreAsync(ScenarioIo io)
    {
        Task<WireMessage?> Send(string method, JsonNode? data = null, int timeoutMs = 5000)
            => io.SendAsync(method, data, timeoutMs);

        void Check(bool ok, string name) => io.Check(ok, name);
        int Int(JsonNode? data, string key) => ScenarioIo.Int(data, key);
        string Text(JsonNode? data, string key) => ScenarioIo.Text(data, key);

        using var window = new TestWindow(640, 360);
        Console.WriteLine($"scenario: interruption.minimize  test window=0x{window.Handle:X} client={window.ClientWidth}x{window.ClientHeight}");

        var start = await Send(Methods.StartTask, new JsonObject
        {
            ["taskId"] = "capture.longrun",
            ["hwnd"] = $"0x{window.Handle:X}",
            ["captureMode"] = "Wgc",
            ["targetFps"] = 15,
            // 上限压到 15s：万一还原后没能抢回前台，这条场景要快速红，而不是卡满默认的 2 分钟。
            ["maxInterruptionMs"] = 15000,
        });
        Check(start?.Error is null, $"启动长跑任务（{start?.Error}）");
        await Task.Delay(350);

        Screens.Minimize(window.Handle);
        Console.WriteLine("  已最小化，等闸门关闸…");

        var closed = false;
        var reason = string.Empty;
        var closedWatch = Stopwatch.StartNew();
        while (closedWatch.ElapsedMilliseconds < 3000)
        {
            await Task.Delay(100);
            var probe = await Send(Methods.QueryState);
            if (probe?.Data?["interrupted"]?.GetValue<bool>() == true)
            {
                closed = true;
                reason = Text(probe.Data, "interruptReason");
                break;
            }
        }

        Check(closed, "最小化后闸门在 3s 内关闭");
        Check(reason is "minimized" or "not-foreground", $"关闸原因写明环境问题（{reason}）");
        Check(Int((await Send(Methods.QueryState))?.Data, "heldKeys") == 0, "中断期间没有按住的键");

        // 关键：任务必须是“等住”，而不是失败退出——这是 8 小时挂机的分水岭。
        await Task.Delay(1200);
        var waiting = await Send(Methods.QueryState);
        Check(Text(waiting?.Data, "runningTask") == "capture.longrun",
            $"中断 1.2s 后任务仍在跑（{Text(waiting?.Data, "runningTask")}）");
        Check(waiting?.Data?["interrupted"]?.GetValue<bool>() == true, "等待期间闸门仍关着");
        // state 是“当前运行”的状态字；lastStatus 是上一轮已经收尾的结论（上一轮可能是超时失败），
        // 拿它判断“这一轮有没有失败”会读到陈旧值。
        Check(Text(waiting?.Data, "state") == "running",
            $"等待期间状态字仍是 running（{Text(waiting?.Data, "state")}）");

        Screens.RestoreForeground(window.Handle);
        if (!Screens.IsForeground(window.Handle))
        {
            // 前台锁/别的窗口抢占时恢复判定根本走不通：明确报“环境不允许”，别让它红得像功能坏了。
            Console.WriteLine("  还原后没能抢回前台（前台锁或被别的窗口抢占），这条场景需要空闲桌面重跑");
            Check(false, "还原后测试窗口回到前台（环境不允许：请关掉抢焦点的窗口后重跑）");
            await Send(Methods.Stop);
            return;
        }

        Console.WriteLine("  已还原并抢前台，等任务自己继续…");

        var resumed = false;
        var doneWatch = Stopwatch.StartNew();
        string lastStatus = string.Empty;
        while (doneWatch.ElapsedMilliseconds < 12000)
        {
            await Task.Delay(150);
            var probe = await Send(Methods.QueryState);
            if (probe?.Data?["interrupted"]?.GetValue<bool>() == false) resumed = true;
            lastStatus = Text(probe?.Data, "lastStatus");
            if (resumed && Text(probe?.Data, "runningTask").Length == 0) break;
        }

        Check(resumed, "还原后闸门重新打开");
        Check(Int((await Send(Methods.QueryState))?.Data, "interruptGeneration") >= 1, "开闸推进了代次（旧观察作废）");
        var final = await Send(Methods.QueryState);
        Check(Text(final?.Data, "runningTask").Length == 0 && lastStatus == "Succeeded",
            $"任务自己跑完并成功（{lastStatus} / {Text(final?.Data, "lastReason")}）");

        await Send(Methods.Stop);
        await Task.Delay(500);
    }
}
