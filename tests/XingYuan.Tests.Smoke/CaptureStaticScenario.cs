using System.Text.Json.Nodes;
using XingYuan.Core.Ipc;

// capture.static（M2 收口）：静止画面“还看得见”的证据。
// 缺陷在实现前就已复现过：WGC 在静止窗口上只投一帧，之后内容帧龄一直涨，
// 旧判据只看内容帧龄 → 任务在剧情页/拾取列表上永远读不到帧（也就永远点不下去）。
// 这里把那条现状变成可回归的断言：内容帧龄该老就老，确认龄必须一直很新。
internal static class CaptureStaticScenario
{
    internal static async Task RunAsync(ScenarioIo io)
    {
        Task<WireMessage?> Send(string method, JsonNode? data = null, int timeoutMs = 5000)
            => io.SendAsync(method, data, timeoutMs);

        void Check(bool ok, string name) => io.Check(ok, name);
        double Num(JsonNode? data, string key) => data?[key]?.GetValue<double>() ?? -1;
        long Seq(JsonNode? data) => data?["seq"]?.GetValue<long>() ?? -1;

        // 关键：窗口必须真的不动。TestWindow 默认自带 16ms 重绘（那是给 fps/ROI 场景用的），
        // 拿那种窗口测“静止画面”是自欺欺人。
        using var window = new TestWindow(640, 360, animated: false);
        Console.WriteLine($"scenario: capture.static  test window=0x{window.Handle:X} client={window.ClientWidth}x{window.ClientHeight}");

        var start = await Send(Methods.StartTask, new JsonObject
        {
            ["taskId"] = "capture.smoke",
            ["hwnd"] = $"0x{window.Handle:X}",
            ["captureMode"] = "Wgc",
            ["targetFps"] = 30,
        });
        Check(start?.Error is null, $"启动采集（{start?.Error}）");

        var first = await WaitFirstFrameAsync(Send);
        if (first?.Data is null)
        {
            Check(false, "静态窗口连第一帧都等不到，本场景无从判定");
            await Send(Methods.Stop);
            return;
        }

        Console.WriteLine($"  首帧 seq={Seq(first.Data)} ageMs={Num(first.Data, "ageMs"):F0} frameConfirmAgeMs={Num(first.Data, "frameConfirmAgeMs"):F0}");

        // 等 1.2 秒再看：静止画面的内容帧龄应该明显变老，而确认龄始终很短。
        await Task.Delay(1200);
        var second = await Send(Methods.CapturePreview, null, 15000);
        if (second?.Data is null)
        {
            Check(false, $"第二次取帧失败（{second?.Error}）");
            await Send(Methods.Stop);
            return;
        }

        var seqBefore = Seq(first.Data);
        var seqAfter = Seq(second.Data);
        var contentAge = Num(second.Data, "ageMs");
        var confirmAge = Num(second.Data, "frameConfirmAgeMs");

        if (seqAfter != seqBefore && contentAge < 800)
        {
            // 环境不静止（窗口被反复合成、或别的进程在动它）：明确记为跳过，不伪装通过。
            Console.WriteLine($"  环境不静止（seq {seqBefore}→{seqAfter}，ageMs={contentAge:F0}）：跳过静止画面断言");
            await Send(Methods.Stop);
            await Task.Delay(300);
            return;
        }

        Check(contentAge >= 800, $"画面确实静止：内容帧龄 {contentAge:F0}ms（seq {seqBefore}→{seqAfter}）");
        Check(confirmAge <= 500, $"静止画面仍有确认心跳：确认龄 {confirmAge:F0}ms");
        Check(confirmAge < contentAge, $"两个龄分开记账：确认 {confirmAge:F0}ms < 内容 {contentAge:F0}ms");
        Check(await Send(Methods.CapturePreview) is { Error: null }, "静止画面上 CapturePreview 照常有帧（任务读帧依赖这条）");

        var state = await Send(Methods.QueryState);
        Check(ScenarioIo.Text(state?.Data, "captureMode") == "Wgc", $"仍是 WGC（{ScenarioIo.Text(state?.Data, "captureMode")}）");

        await Send(Methods.Stop);
        await Task.Delay(300);
    }

    private static async Task<WireMessage?> WaitFirstFrameAsync(Func<string, JsonNode?, int, Task<WireMessage?>> send)
    {
        var deadline = Environment.TickCount64 + 8000;
        while (Environment.TickCount64 < deadline)
        {
            var preview = await send(Methods.CapturePreview, null, 5000);
            if (preview?.Data is not null) return preview;
            await Task.Delay(150);
        }

        return null;
    }
}
