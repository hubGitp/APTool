using System.Diagnostics;
using System.Text.Json.Nodes;
using XingYuan.Core.Ipc;

// 1-7 的端到端场景（整轮第 23 个）。硬断言（状态机、配准、失败原因）在 Core 合成帧上做，
// 这里只验“接线对不对”：参数真的进了任务、缺件真的变具名原因、不可逆动作一次都没发生、
// 失败后不自动重跑。真机画面上没有任何合成锚点/模板能命中，所以“合法输入”那条只该停在
// map-not-open —— 这本身就是 fail-closed 的证据。
internal static class TeleportScenario
{
    internal static async Task RunAsync(ScenarioIo io)
    {
        Task<WireMessage?> Send(string method, JsonNode? data = null, int timeoutMs = 15000)
            => io.SendAsync(method, data, timeoutMs);
        void Check(bool ok, string name) => io.Check(ok, name);

        using var window = new TestWindow(1280, 720);
        Console.WriteLine($"scenario: teleport.go  test window=0x{window.Handle:X}");

        var anchors = FindRepoFile("data/scenes/anchors.json");
        var templates = FindRepoFile("data/scenes/teleport.json");
        var package = FindRepoFile("data/map/starter-plain.json");
        Check(anchors is not null && templates is not null && package is not null,
            $"锁定的输入都在仓库里（anchors={anchors is not null} templates={templates is not null} package={package is not null}）");
        if (anchors is null || templates is null || package is null) return;

        // 临时件放在测试自己的数据目录里（workspace-file-guard：不许往系统 Temp 写），
        // 这样“缺件/坏件”这些故意造出来的输入也跟着数据隔离一起被清掉。
        var root = Path.Combine(TestPaths.DataDir, "teleport-scenario");
        Directory.CreateDirectory(root);
        var missingAnchors = Path.Combine(root, "no-anchors.json");
        var missingTemplates = Path.Combine(root, "no-teleport.json");
        var missingPackage = Path.Combine(root, "no-map.json");
        var broken = Path.Combine(root, "broken-teleport.json");
        File.WriteAllText(broken, "{\"version\":1,\"templates\":[{\"id\":\"tp.x\",\"gray\":\"AA==\"}]}");

        // 1) 一个参数都没有：没有目标的传送等于随机传送，必须先死在参数校验上。
        var noTarget = await RunOnce(Send, window, new JsonObject { ["taskId"] = "teleport.go" });
        Check(noTarget.Status == "Failed" && Is(noTarget.Reason, "config-invalid:target"),
            $"缺 target → config-invalid:target（{noTarget.Status} {noTarget.Reason}）");

        // 2) 参数名对但值非法：说清是哪个字段，不许退回默认策略。
        var badPolicy = await RunOnce(Send, window, new JsonObject
        {
            ["taskId"] = "teleport.go",
            ["target"] = "t-gate",
            ["nodePolicy"] = "guess",
        });
        Check(badPolicy.Status == "Failed" && Is(badPolicy.Reason, "config-invalid:nodePolicy"),
            $"nodePolicy 非法 → config-invalid:nodePolicy（{badPolicy.Status} {badPolicy.Reason}）");

        // 3) 不可续跑：带 resumeFrom 起跑必须在动状态之前被拒（NotResumable 而不是“续跑后重放输入”）。
        var resumeProbe = Base(window);
        resumeProbe["resumeFrom"] = "run-any";
        var resumeBlocked = await Send(Methods.StartTask, resumeProbe, 15000);
        Check(resumeBlocked?.Error == "resume-unavailable:not-resumable",
            $"resumeFrom 被拒 → resume-unavailable:not-resumable（{resumeBlocked?.Error}）");

        // 4) 缺锚点文件：报的是“缺哪个锚点”，而不是泛指文件不存在——真机上要能一眼看出该补哪个锚点。
        var noAnchor = await RunOnce(Send, window, Valid(anchors, templates, package, missingAnchors, null));
        Check(noAnchor.Status == "Failed" && Is(noAnchor.Reason, "teleport-anchors-missing:map.title"),
            $"缺锚点 → teleport-anchors-missing:map.title（{noAnchor.Status} {noAnchor.Reason}）");

        // 5) 缺模板 / 6) 模板写坏：两种要分得开，前者是没铺数据，后者是数据本身坏了。
        var noTemplate = await RunOnce(Send, window, Valid(anchors, templates, package, null, missingTemplates));
        Check(noTemplate.Status == "Failed" && noTemplate.Reason.Contains("teleport-templates-missing", StringComparison.Ordinal),
            $"缺模板 → teleport-templates-missing（{noTemplate.Status} {noTemplate.Reason}）");

        var badTemplate = await RunOnce(Send, window, Valid(anchors, templates, package, null, broken));
        Check(badTemplate.Status == "Failed" && Is(badTemplate.Reason, "teleport-templates-invalid"),
            $"模板写坏 → teleport-templates-invalid（{badTemplate.Status} {badTemplate.Reason}）");

        // 7) 缺地图包：失败原因里必须带路径，否则不知道去找哪张图。
        var noPackage = await RunOnce(Send, window, Valid(anchors, templates, missingPackage, null, null));
        Check(noPackage.Status == "Failed" && Is(noPackage.Reason, $"map-package-missing:{missingPackage}"),
            $"缺地图包 → map-package-missing:<路径>（{noPackage.Reason}）");

        // 8) 包哈希漂移：把 raw 源文件改一个字节，包就不能再被相信。
        var drift = await DriftPackage(root, package);
        var drifted = await RunOnce(Send, window, Valid(anchors, templates, drift, null, null));
        Check(drifted.Status == "Failed" && drifted.Reason.Contains("map-package-drift", StringComparison.Ordinal),
            $"源哈希漂移 → map-package-drift（{drifted.Status} {drifted.Reason}）");

        var synthetic = await RunOnce(Send, window, Valid(anchors, templates, package, null, null));
        Check(synthetic.Status == "Failed" && Is(synthetic.Reason, "teleport-templates-invalid:synthetic"),
            $"正式传送拒绝合成模板（{synthetic.Status} {synthetic.Reason}）");

        var fixtureTemplates = Path.Combine(root, "teleport-scene-check.json");
        var fixture = JsonNode.Parse(File.ReadAllText(templates))!.AsObject();
        fixture["source"] = "smoke-fixture";
        File.WriteAllText(fixtureTemplates, fixture.ToJsonString());
        // 9) 测试模板可用，但桌面不是游戏画面，等待超时后报 map-not-open。
        var closed = await RunOnce(Send, window, Valid(anchors, fixtureTemplates, package, null, null));
        Check(closed.Status == "Failed" && Is(closed.Reason, "map-not-open"),
            $"非 Map 场景 → map-not-open（{closed.Status} {closed.Reason}）");

        // 10) 失败原因真的落进台账，而不是只在内存里。
        Check(closed.Steps.Any(l => l.StartsWith("teleport.fail", StringComparison.Ordinal) && l.Contains("map-not-open")),
            $"台账记下 teleport.fail:map-not-open（{Head(closed.Steps)}）");

        // 11) 不可逆动作一次都没发生：地图没打开之前不许出现选中/确认。
        Check(closed.Steps.All(l => !l.StartsWith("teleport.select", StringComparison.Ordinal)
                && !l.StartsWith("teleport.confirm", StringComparison.Ordinal)),
            "地图没打开时没有点选/确认（不可逆动作 0 次）");

        // 12) 失败不自动重跑：失败收尾之后再等一会儿，不该冒出新的 teleport.go 起跑记录
        //    （HasIrreversibleSteps + NotResumable 的底线：传送失败只报原因，不自己再试一次）。
        var cutoff = DateTime.UtcNow;
        await Task.Delay(1500);
        var restarts = RunLedgerProbe.StartsSince(cutoff).Count(s => s.TaskId == "teleport.go");
        Check(restarts == 0, $"失败后没有自动重跑（1.5s 内新增起跑 {restarts} 次）");

        // 13) 同样的输入再跑一次，结论一字不差：没随机、没依赖上一次的内存状态。
        var again = await RunOnce(Send, window, Valid(anchors, templates, package, null, null));
        Check(again.Reason == closed.Reason, $"同一输入两次结论一致（{closed.Reason} / {again.Reason}）");

        await Send(Methods.Stop, null, 20000);
    }

    private static JsonObject Base(TestWindow window) => new()
    {
        ["taskId"] = "teleport.go",
        ["hwnd"] = $"0x{window.Handle:X}",
        ["captureMode"] = "Wgc",
        ["targetFps"] = 15,
    };

    /// <summary>
    /// 任务失败原因回包时会带一层 <c>&lt;taskId&gt;: </c> 前缀（台账口径），
    /// 这里比对“具名原因本身”，前缀不算结论的一部分。
    /// </summary>
    private static bool Is(string reason, string expected)
        => reason == expected || reason.EndsWith($": {expected}", StringComparison.Ordinal);

    /// <summary>一份“除了某一个输入之外都合法”的起跑数据。传 null 表示用仓库里的那份。</summary>
    private static JsonObject Valid(string anchors, string templates, string package, string? anchorsPath, string? templatesPath)
    {
        var data = new JsonObject
        {
            ["taskId"] = "teleport.go",
            ["target"] = "t-gate",
            ["anchors"] = anchorsPath ?? anchors,
            ["templates"] = templatesPath ?? templates,
            ["mapPath"] = package,
            ["openMap"] = false,
            ["timeoutMs"] = 6000,
            ["scanTimeoutMs"] = 200,
        };
        return data;
    }

    /// <summary>把包和它的 raw 源文件复制一份，改坏其中一个源文件，得到“哈希对不上”的包。</summary>
    private static Task<string> DriftPackage(string root, string package)
    {
        var dir = Path.Combine(root, "drift");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        var copy = Path.Combine(dir, Path.GetFileName(package));
        File.Copy(package, copy);
        // 源的相对路径是相对 raw/<mapId>/ 的（导入器的口径），复制出来的包也要是这个形状，
        // 否则被测的是“找不到源文件”，而不是“哈希对不上”。
        var raw = Path.Combine(dir, "raw", Path.GetFileNameWithoutExtension(package));
        Directory.CreateDirectory(raw);
        var origin = Path.Combine(Path.GetDirectoryName(package)!, "raw", Path.GetFileNameWithoutExtension(package));
        foreach (var source in Directory.GetFiles(origin))
        {
            File.Copy(source, Path.Combine(raw, Path.GetFileName(source)));
        }

        var victim = Path.Combine(raw, "map.json");
        File.WriteAllText(victim, "{\"tampered\":true}");
        return Task.FromResult(copy);
    }

    /// <summary>
    /// 跑一次并等它**这次**跑完：判据是本 runId 的台账落了 run.end，
    /// 不用“state==idle”（上一次运行的终态会让等待立刻返回）。
    /// </summary>
    private static async Task<RunResult> RunOnce(
        Func<string, JsonNode?, int, Task<WireMessage?>> send, TestWindow window, JsonObject extra)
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

        var ledger = await RunLedgerProbe.WaitAsync(runId, l => l.HasEnd, 30000);
        var status = ledger is null ? "Timeout" : RunLedgerProbe.StatusText(ledger);
        var reason = ledger?.Record.Error ?? string.Empty;
        await WaitIdle(send);
        return new RunResult(status, reason, runId, RunLedgerProbe.Render(ledger));
    }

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

    private static string Head(string[] steps) => steps.Length == 0 ? "台账为空" : steps[^1];

    private static string? FindRepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir.FullName, relative.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }

        return null;
    }

    private sealed record RunResult(string Status, string Reason, string RunId, string[] Steps);
}
