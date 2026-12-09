using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using XingYuan.Core.Ipc;

// 1-4 的端到端场景。硬断言（20 类 × 10 行的点击正确性）在 Core 合成帧上做，
// 这里只验“接线对不对”：模板/条带参数真的进了任务、结论真的写进台账、
// 坏模板与坏参数真的变成一条任务失败理由，而不是把 Worker 带走。
internal static class PickupScenario
{
    private static string RunsDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XingYuan", "worker", "runs");

    internal static async Task RunAsync(ScenarioIo io)
    {
        Task<WireMessage?> Send(string method, JsonNode? data = null, int timeoutMs = 15000)
            => io.SendAsync(method, data, timeoutMs);
        void Check(bool ok, string name) => io.Check(ok, name);

        using var window = new TestWindow(1280, 720);
        Console.WriteLine($"scenario: pickup.rows  test window=0x{window.Handle:X}");

        var templates = PickupFixtures.WriteTemplates(Path.Combine(Path.GetTempPath(), "xy-pickup", "interact.json"));
        Check(File.Exists(templates), $"合成模板已落盘（{templates}）");

        // 1) 正常路径：真实桌面上没有合成图标，所以只该空转后按 maxRounds 收工，一次都不许点。
        var ok = await RunOnce(Send, window, new JsonObject
        {
            ["taskId"] = "pickup.rows",
            ["templates"] = templates,
            ["maxRounds"] = 4,
            ["maxClicks"] = 2,
            ["delayMs"] = 20,
        });
        Check(ok.Status == "Succeeded", $"pickup.rows 跑完（{ok.Status} {ok.Reason}）");
        Check(ok.Steps.Any(l => l.Contains("pickup.summary") && l.Contains("clicks=0")), $"台账记下 clicks=0（{Head(ok.Steps)}）");
        Check(ok.Steps.All(l => !l.Contains("pickup.click.")), "屏幕上没有已知图标时一次都没点");

        // 2) 模板文件不存在：必须是一条失败理由，而不是未处理异常。
        var missing = await RunOnce(Send, window, new JsonObject
        {
            ["taskId"] = "pickup.rows",
            ["templates"] = Path.Combine(Path.GetTempPath(), "xy-pickup", "no-such.json"),
            ["maxRounds"] = 2,
            ["delayMs"] = 20,
        });
        Check(missing.Status == "Failed" && missing.Reason.Contains("templates-missing"),
            $"模板缺失 → templates-missing（{missing.Status} {missing.Reason}）");

        // 3) 模板文件写坏（灰度长度不对）：同样只能是失败理由。
        var broken = Path.Combine(Path.GetTempPath(), "xy-pickup", "broken.json");
        Directory.CreateDirectory(Path.GetDirectoryName(broken)!);
        File.WriteAllText(broken, "{\"version\":1,\"templates\":[{\"id\":\"x\",\"gray\":\"AA==\"}]}");
        var invalid = await RunOnce(Send, window, new JsonObject
        {
            ["taskId"] = "pickup.rows",
            ["templates"] = broken,
            ["maxRounds"] = 2,
            ["delayMs"] = 20,
        });
        Check(invalid.Status == "Failed" && invalid.Reason.Contains("templates-invalid"),
            $"模板写坏 → templates-invalid（{invalid.Status} {invalid.Reason}）");

        // 4) 条带参数坏：参数错就说参数错，不许悄悄退回默认条带继续点。
        var badBand = await RunOnce(Send, window, new JsonObject
        {
            ["taskId"] = "pickup.rows",
            ["templates"] = templates,
            ["band"] = "1,2,3",
            ["maxRounds"] = 2,
            ["delayMs"] = 20,
        });
        Check(badBand.Status == "Failed" && badBand.Reason.Contains("band-invalid"),
            $"条带参数坏 → band-invalid（{badBand.Status} {badBand.Reason}）");

        Check(ok.RunId != missing.RunId && missing.RunId != invalid.RunId && invalid.RunId != badBand.RunId, "四次运行各有一份台账");
        await Send(Methods.Stop, null, 20000);
    }

    /// <summary>
    /// 跑一次任务并等它**这次**跑完：完成信号取台账里本 runId 的 <c>run.end</c>，
    /// 不用“state==idle”当判据——上一次运行的终态会让等待立刻返回（1-3 踩过这个坑）。
    /// </summary>
    private static async Task<RunResult> RunOnce(
        Func<string, JsonNode?, int, Task<WireMessage?>> send,
        TestWindow window,
        JsonObject extra)
    {
        var data = new JsonObject
        {
            ["hwnd"] = $"0x{window.Handle:X}",
            ["captureMode"] = "Wgc",
            ["targetFps"] = 15,
        };
        foreach (var pair in extra.ToList())
        {
            extra.Remove(pair.Key);
            data[pair.Key] = pair.Value;
        }

        var start = await send(Methods.StartTask, data, 20000);
        var runId = ScenarioIo.Text(start?.Data, "runId");
        if (start?.Error is not null || runId.Length == 0)
        {
            return new RunResult("StartFailed", start?.Error ?? "no-runId", runId, Array.Empty<string>());
        }

        var path = Path.Combine(RunsDir, runId + ".jsonl");
        var watch = Stopwatch.StartNew();
        var status = "Timeout";
        var reason = string.Empty;
        while (watch.ElapsedMilliseconds < 30000)
        {
            if (TryReadEnd(path, out var seen, out var why))
            {
                (status, reason) = (seen, why);
                break;
            }
            await Task.Delay(100);
        }

        // 台账先落 run.end、Worker 才把状态收回 idle：不等这一段，下一次 StartTask 会撞 busy: running。
        await WaitIdle(send);

        return new RunResult(status, reason, runId, ReadLines(path));
    }

    /// <summary>等 Worker 真的不在 running（暂停闸门按着的时候会是 paused，也算放开了）。</summary>
    private static async Task WaitIdle(Func<string, JsonNode?, int, Task<WireMessage?>> send)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 10000)
        {
            var state = ScenarioIo.Text((await send(Methods.QueryState, null, 5000))?.Data, "state");
            if (state != "running" && state != "starting") return;
            await Task.Delay(100);
        }
    }

    /// <summary>
    /// 终态只认本 runId 台账里那一行 <c>run.end</c>。不能读 <c>QueryState</c> 的
    /// lastStatus/lastReason：那是「最近一次任务」的全局字段，台账落盘与状态回写之间有一个窗口，
    /// 上一轮的 Succeeded 会被这一次读到（整轮矩阵连跑时实测偶发）。
    /// </summary>
    private static bool TryReadEnd(string path, out string status, out string reason)
    {
        status = "Timeout";
        reason = string.Empty;
        var line = ReadLines(path).LastOrDefault(l => l.Contains("\"run.end\""));
        if (line is null) return false;
        try
        {
            var evt = JsonNode.Parse(line);
            int? code = evt?["Status"]?.GetValue<int>();
            status = code switch
            {
                null => "Timeout",
                2 => "Succeeded",
                3 => "Failed",
                4 => "Canceled",
                _ => "Running",
            };
            reason = evt?["Detail"]?.GetValue<string>() ?? string.Empty;
            return true;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            return false; // 读到半行：等下一轮刷新
        }
    }

    /// <summary>台账是边写边读：必须共享读，否则共享冲突会以未处理异常的形式带走测试进程。</summary>
    private static string[] ReadLines(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (IOException)
        {
            return Array.Empty<string>();
        }
    }

    private static string Head(string[] steps) => steps.Length == 0 ? "台账为空" : steps[^1];

    private sealed record RunResult(string Status, string Reason, string RunId, string[] Steps);
}
