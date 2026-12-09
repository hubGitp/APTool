using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using XingYuan.Core.Ipc;
using XingYuan.Core.Vision;

// 1-5 的端到端场景。硬断言（命中/去重/选项/预算）在 Core 合成帧上做，
// 这里只验“接线对不对”：锚点文件真的被读、控件缺失真的变成一条失败理由、
// 桌面上没有合成控件时必须一次都不点（fail-closed），以及终态只认本 runId 的 run.end。
internal static class DialogScenario
{
    private static string RunsDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XingYuan", "worker", "runs");

    private static string TempDir => Path.Combine(Path.GetTempPath(), "xy-dialog");

    internal static async Task RunAsync(ScenarioIo io)
    {
        Task<WireMessage?> Send(string method, JsonNode? data = null, int timeoutMs = 15000)
            => io.SendAsync(method, data, timeoutMs);
        void Check(bool ok, string name) => io.Check(ok, name);

        using var window = new TestWindow(1280, 720);
        Console.WriteLine($"scenario: dialog.skip  test window=0x{window.Handle:X}");

        var full = DialogFixtures.WriteAnchors(Path.Combine(TempDir, "anchors.ok.json"));
        Check(File.Exists(full), $"合成锚点已落盘（{full}）");

        // 1) 正常路径：真实桌面上没有合成控件图案，所以只该空转后按 idleFinishMs 收工，一次都不许点。
        var ok = await RunOnce(Send, window, Anchors(full, new JsonObject
        {
            ["maxClicks"] = 2,
            ["idleFinishMs"] = 1000,
            ["delayMs"] = 100,
        }));
        Check(ok.Status == "Succeeded", $"dialog.skip 跑完（{ok.Status} {ok.Reason}）");
        Check(ok.Steps.Any(l => l.Contains("dialog.summary") && l.Contains("clicks=0")),
            $"台账记下 clicks=0（{Head(ok.Steps)}）");
        Check(ok.Steps.Any(l => l.Contains("dialog.summary") && l.Contains("reason=no-controls")),
            "收工理由是 no-controls（正常收工，不是失败）");
        Check(ok.Steps.All(l => !l.Contains("dialog.click")), "屏幕上没有过阈值的控件时一次都没点");

        // 2) 锚点文件不存在：必须是一条失败理由，而不是未处理异常。
        var missing = await RunOnce(Send, window, Anchors(Path.Combine(TempDir, "no-such.json"), new JsonObject
        {
            ["idleFinishMs"] = 1000,
        }));
        Check(missing.Status == "Failed" && missing.Reason.Contains("anchors-missing"),
            $"锚点缺失 → anchors-missing（{missing.Status} {missing.Reason}）");

        // 3) 锚点文件写坏（不是 JSON）：同样只能是失败理由。
        var broken = Path.Combine(TempDir, "anchors.broken.json");
        Directory.CreateDirectory(Path.GetDirectoryName(broken)!);
        File.WriteAllText(broken, "{ \"scenes\": [ 这不是JSON");
        var invalid = await RunOnce(Send, window, Anchors(broken, new JsonObject
        {
            ["idleFinishMs"] = 1000,
        }));
        Check(invalid.Status == "Failed" && invalid.Reason.Contains("anchors-invalid"),
            $"锚点写坏 → anchors-invalid（{invalid.Status} {invalid.Reason}）");

        // 4) 锚点能读但缺关键控件：报的是「数据不全」，不许带着半套控件继续点。
        var noSkip = WriteAnchorsWithout(DialogControls.SkipControl, Path.Combine(TempDir, "anchors.no-skip.json"));
        var incomplete = await RunOnce(Send, window, Anchors(noSkip, new JsonObject
        {
            ["idleFinishMs"] = 1000,
        }));
        Check(incomplete.Status == "Failed" && incomplete.Reason.Contains("dialog-controls-missing"),
            $"缺 ctl.skip → dialog-controls-missing（{incomplete.Status} {incomplete.Reason}）");

        // 5) 选择参数非法：按位置选是刻意的取舍，写错了就直说，不许退回默认去点。
        var badChoice = await RunOnce(Send, window, Anchors(full, new JsonObject
        {
            ["choice"] = "nth:x",
            ["idleFinishMs"] = 1000,
        }));
        Check(badChoice.Status == "Failed" && badChoice.Reason.Contains("choice-invalid"),
            $"choice 非法 → choice-invalid（{badChoice.Status} {badChoice.Reason}）");

        var ids = new[] { ok.RunId, missing.RunId, invalid.RunId, incomplete.RunId, badChoice.RunId };
        Check(ids.All(id => id.Length > 0) && ids.Distinct().Count() == ids.Length, "五次运行各有一份台账");
        await Send(Methods.Stop, null, 20000);
    }

    /// <summary>把 anchors 路径和这次要覆盖的参数合成一份 StartTask 载荷（顺序无关）。</summary>
    private static JsonObject Anchors(string path, JsonObject extra)
    {
        var data = new JsonObject { ["anchors"] = path, ["taskId"] = "dialog.skip" };
        foreach (var pair in extra.ToList())
        {
            extra.Remove(pair.Key);
            data[pair.Key] = pair.Value;
        }

        return data;
    }

    /// <summary>由合成锚点集派生出“故意缺一个控件”的 anchors.json：走同一套 ToJson/Parse。</summary>
    private static string WriteAnchorsWithout(string name, string path)
    {
        var full = DialogFixtures.Build();
        var set = new SceneAnchorSet();
        if (full.BandOf(SceneId.Dialog) is { } band) set.SetBand(SceneId.Dialog, band);
        if (full.SourceOf(SceneId.Dialog) is { } source) set.SetSource(SceneId.Dialog, source);
        foreach (var anchor in full.AnchorsOf(SceneId.Dialog))
        {
            if (anchor.Name == name) continue;
            set.Add(SceneId.Dialog, anchor, DialogFixtures.SceneThreshold);
        }

        var dest = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.WriteAllText(dest, set.ToJson());
        return dest;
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
    /// 上一轮的 Succeeded 会被这一次读到（1-4 踩过）。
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
