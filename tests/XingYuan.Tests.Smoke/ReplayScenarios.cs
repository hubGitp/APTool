using System.Text.Json.Nodes;
using XingYuan.Core.Ipc;

// 0-8 整改的两个门禁场景。独立成文件是为了不再往已经两千多行的 Program.cs 里堆新逻辑：
// 交互能力（发命令、等回包、记断言）通过 ScenarioIo 传进来，场景代码只管业务断言。

/// <summary>与 Worker 交互的三件事：发一条等回包、发一条不等回包、记一条断言。</summary>
internal readonly record struct ScenarioIo(
    Func<string, JsonNode?, int, Task<WireMessage?>> Send,
    Func<string, JsonNode?, Task<(long Id, Task<WireMessage> Reply)>> Begin,
    Action<bool, string> Check,
    /// <summary>Worker 进程号（Hello 里带）。只有 capture.leak 这类要看进程指标的场景用得上。</summary>
    Func<int>? WorkerPid = null)
{
    public Task<WireMessage?> SendAsync(string method, JsonNode? data = null, int timeoutMs = 5000)
        => Send(method, data, timeoutMs);

    public Task<(long Id, Task<WireMessage> Reply)> BeginAsync(string method, JsonNode? data = null)
        => Begin(method, data);

    public static int Int(JsonNode? data, string key) => data?[key]?.GetValue<int>() ?? 0;

    public static string Text(JsonNode? data, string key) => data?[key]?.ToString() ?? "";
}

internal static class ReplayScenarios
{
    /// <summary>
    /// 0-8 整改门禁：Stop 回包必须等于「收尾完成」。
    /// 以前 Stop 只登记取消就回包并置 idle，准备段/运行段的交错能让新任务跑在回放帧源与假输入后端上。
    /// 素材只录一次、复用 20 轮：每轮重录会把这条场景拖到分钟级。
    /// </summary>
    internal static async Task ReplaySettleAsync(ScenarioIo io)
    {
        Task<WireMessage?> Send(string method, JsonNode? data = null, int timeoutMs = 5000)
            => io.SendAsync(method, data, timeoutMs);

        Task<(long Id, Task<WireMessage> Reply)> Begin(string method, JsonNode? data = null)
            => io.BeginAsync(method, data);

        void Check(bool ok, string name) => io.Check(ok, name);
        int Int(JsonNode? data, string key) => ScenarioIo.Int(data, key);
        string Text(JsonNode? data, string key) => ScenarioIo.Text(data, key);

        using var window = new TestWindow(640, 360);
        Console.WriteLine($"scenario: replay.settle  test window=0x{window.Handle:X} client={window.ClientWidth}x{window.ClientHeight}");

        var start = await Send(Methods.StartTask, new JsonObject
        {
            ["taskId"] = "capture.smoke",
            ["hwnd"] = $"0x{window.Handle:X}",
            ["captureMode"] = "Wgc",
            ["targetFps"] = 15,
        });
        Check(start?.Error is null, $"启动采集（{start?.Error}）");
        await Task.Delay(1500);

        var recordingName = $"replay-settle-{DateTime.Now:HHmmss}";
        var recordStart = await Send(Methods.RecordStart, new JsonObject { ["name"] = recordingName });
        Check(recordStart?.Error is null, $"开始录制（{recordStart?.Error}）");
        var recordingDir = Text(recordStart?.Data, "directory");

        var demo = await Send(Methods.StartTask, new JsonObject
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
        Check(Int(recordStop?.Data, "actions") >= 10, $"录到动作 actions={Int(recordStop?.Data, "actions")}");

        var settleFailures = 0;
        for (var round = 1; round <= 20; round++)
        {
            // 起回放后不等待、立刻 Stop：准备段（拆源/开文件/换源/换后端）正是最窄的那个窗口。
            var replay = await Begin(Methods.ReplayRun, new JsonObject
            {
                ["recording"] = recordingDir,
                ["timeoutMs"] = 15000,
            });

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var stop = await Send(Methods.Stop, null, 8000);
            watch.Stop();

            // (a) 回包自报收尾完成，而不是“我只登记了取消”
            var settled = stop?.Data?["settled"]?.GetValue<bool>() ?? false;
            if (!settled)
            {
                settleFailures++;
                Console.WriteLine($"  第 {round} 轮 settled=false settleMs={Int(stop?.Data, "settleMs")} pending={Text(stop?.Data, "pending")} stopMs={watch.ElapsedMilliseconds}");
            }

            // (b) 回包一到、零延时查状态：帧源与输入后端必须已经干净
            var stateNow = await Send(Methods.QueryState);
            var backendNow = Text(stateNow?.Data, "inputBackend");
            if (!(settled && Text(stateNow?.Data, "state") == "idle" && backendNow.Length > 0 && backendNow != "fake"
                  && stateNow?.Data?["runningTask"] is null))
            {
                settleFailures++;
                Console.WriteLine($"  第 {round} 轮回包后状态不干净：settled={settled} state={Text(stateNow?.Data, "state")} inputBackend={backendNow} runningTask={Text(stateNow?.Data, "runningTask")}");
            }
            // (c) 紧接着接新任务：必须真的跑起来，名字也不能被晚到的收尾抹掉。
            // fps 是「满 1 秒才更新一次」的窗口指标（见 BitBltFrameSource 的 _lastFpsAt 逻辑，启动时置 0），
            // 恰好在 1 秒处取一次样等于和采样窗口边界赛跑——这里给 3 秒上限轮询，测的是「真出帧」而不是相位。
            var relaunch = await Send(Methods.StartTask, new JsonObject
            {
                ["taskId"] = "capture.longrun",
                ["hwnd"] = $"0x{window.Handle:X}",
                ["captureMode"] = "Wgc",
                ["targetFps"] = 15,
            });
            var relaunchWatch = System.Diagnostics.Stopwatch.StartNew();
            var fpsLive = 0.0;
            while (relaunchWatch.ElapsedMilliseconds < 3000)
            {
                await Task.Delay(200);
                var probe = await Send(Methods.QueryState);
                fpsLive = probe?.Data?["fps"]?.GetValue<double>() ?? 0;
                if (fpsLive > 0) break;
            }
            var live = await Send(Methods.QueryState);
            await Task.Delay(300);
            var later = await Send(Methods.QueryState);
            if (!(relaunch?.Error is null && fpsLive > 0
                  && Text(live?.Data, "runningTask") == "capture.longrun"
                  && Text(later?.Data, "runningTask") == "capture.longrun"))
            {
                settleFailures++;
                Console.WriteLine($"  第 {round} 轮新任务没跑起来：error={relaunch?.Error} fps={fpsLive:F1} 首帧耗时={relaunchWatch.ElapsedMilliseconds}ms 首查={Text(live?.Data, "runningTask")} 300ms 后={Text(later?.Data, "runningTask")}");
            }

            // 回放自己的请求也必须收到完成包，不能悬着。
            var replayReply = await Task.WhenAny(replay.Reply, Task.Delay(5000)) == replay.Reply ? await replay.Reply : null;
            if (replayReply is null) Console.WriteLine($"  第 {round} 轮回放请求悬空（未收到完成包）");

            await Send(Methods.Stop);
            await Task.Delay(200);
        }

        Check(settleFailures == 0, $"20 轮「Stop 回包即收尾完成」全部成立（失败 {settleFailures} 次）");
        await Send(Methods.Stop);
        await Task.Delay(500);
    }

    /// <summary>
    /// 「谁装谁拆」的第二个载体：录制装饰器。任务持有租约时发 RecordStop，仍必须换回真实后端。
    /// </summary>
    internal static async Task RecordStopAsync(ScenarioIo io)
    {
        Task<WireMessage?> Send(string method, JsonNode? data = null, int timeoutMs = 5000)
            => io.SendAsync(method, data, timeoutMs);

        void Check(bool ok, string name) => io.Check(ok, name);
        string Text(JsonNode? data, string key) => ScenarioIo.Text(data, key);

        using var window = new TestWindow(640, 360);
        Console.WriteLine($"scenario: record.stop  test window=0x{window.Handle:X} client={window.ClientWidth}x{window.ClientHeight}");

        var start = await Send(Methods.StartTask, new JsonObject
        {
            ["taskId"] = "capture.smoke",
            ["hwnd"] = $"0x{window.Handle:X}",
            ["captureMode"] = "Wgc",
            ["targetFps"] = 15,
        });
        Check(start?.Error is null, $"启动采集（{start?.Error}）");
        await Task.Delay(1500);

        var recordStart = await Send(Methods.RecordStart, new JsonObject { ["name"] = $"record-stop-{DateTime.Now:HHmmss}" });
        Check(recordStart?.Error is null, $"开始录制（{recordStart?.Error}）");
        Check(Text(recordStart?.Data, "inputBackend").StartsWith("recording(", StringComparison.Ordinal),
            $"录制期间输入后端是装饰器（{Text(recordStart?.Data, "inputBackend")}）");

        // 录制期间起一个长跑任务：它按着租约，这正是录制最正常的用法。
        var task = await Send(Methods.StartTask, new JsonObject
        {
            ["taskId"] = "capture.longrun",
            ["hwnd"] = $"0x{window.Handle:X}",
            ["captureMode"] = "Wgc",
            ["targetFps"] = 15,
        });
        Check(task?.Error is null, $"录制期间起任务（{task?.Error}）");
        await Task.Delay(1200);

        var recordStop = await Send(Methods.RecordStop);
        Check(recordStop?.Error is null, $"任务持租约时停止录制（{recordStop?.Error}）");

        var state = await Send(Methods.QueryState);
        var backend = Text(state?.Data, "inputBackend");
        Check(backend.Length > 0 && backend != "fake" && !backend.StartsWith("recording(", StringComparison.Ordinal),
            $"输入后端已回到真实后端（{backend}）");
        Check(Text(state?.Data, "runningTask") == "capture.longrun",
            $"录制收尾没有打断在跑的任务（{Text(state?.Data, "runningTask")}）");

        await Send(Methods.Stop);
        await Task.Delay(500);
    }
}
