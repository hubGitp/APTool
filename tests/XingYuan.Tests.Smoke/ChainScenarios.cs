using System.Diagnostics;
using System.Text.Json.Nodes;
using XingYuan.Core.Ipc;
using XingYuan.Core.Storage;

// 1-3 的三个集成门禁。断言只落在两样东西上：宿主自报的结论（QueryState）与磁盘上的台账——
// 这两样才是用户真能依赖的；中间过程怎么实现的不在断言范围内。
internal static class ChainScenarios
{
    internal static Task RunAsync(string scenario, ScenarioIo io) => scenario switch
    {
        "resume.checkpoint" => ResumeCheckpointAsync(io),
        "chain.sequence" => ChainSequenceAsync(io),
        "chain.failpolicy" => ChainFailPolicyAsync(io),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "未知的 1-3 场景"),
    };


    internal static JsonObject StartData(TestWindow window, JsonObject extra)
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

        return data;
    }

    /// <summary>
    /// 断点续跑：第一次在 sample.5 上失败 → 台账里有 5 条成功检查点 → 带 resumeFrom 重启，
    /// 前 5 步写 skipped(completed)，真正执行从 sample.5 开始（失败那步要重跑，不能算已完成）。
    /// </summary>
    private static async Task ResumeCheckpointAsync(ScenarioIo io)
    {
        Task<WireMessage?> Send(string method, JsonNode? data = null, int timeoutMs = 15000)
            => io.SendAsync(method, data, timeoutMs);
        void Check(bool ok, string name) => io.Check(ok, name);

        using var window = new TestWindow(640, 360);
        Console.WriteLine($"scenario: resume.checkpoint  test window=0x{window.Handle:X}");

        var first = await Send(Methods.StartTask,
            StartData(window, new JsonObject { ["taskId"] = "capture.longrun", ["failAtStep"] = 5 }));
        Check(first?.Error is null, $"启动第一次（{first?.Error}）");
        var firstRunId = ScenarioIo.Text(first?.Data, "runId");
        Check(ScenarioIo.Int(first?.Data, "chainLength") == 1, $"单任务也按段跑，chainLength=1（{ScenarioIo.Int(first?.Data, "chainLength")}）");

        var failed = await WaitStateAsync(Send, d => ScenarioIo.Text(d, "lastStatus") == "Failed", 8000);
        Check(ScenarioIo.Text(failed, "lastReason").Contains("selftest-fail:5", StringComparison.Ordinal),
            $"第一次按 selftest-fail:5 失败（{ScenarioIo.Text(failed, "lastReason")}）");

        var resumable = failed?["resumableRuns"] as JsonArray;
        Check(resumable is { Count: > 0 }, $"可续列表非空（{resumable?.Count ?? 0} 条）");
        var top = resumable?[0] as JsonObject;
        Check(ScenarioIo.Text(top, "runId") == firstRunId, $"可续列表第一条就是刚才那次（{ScenarioIo.Text(top, "runId")}）");
        Check(ScenarioIo.Int(top, "doneSteps") == 5, $"检查点 5 步（{ScenarioIo.Int(top, "doneSteps")}）");
        Check(top?["hasEnd"]?.GetValue<bool>() == true, "第一次是正常收尾的失败（hasEnd=true）");

        var resume = await Send(Methods.StartTask,
            StartData(window, new JsonObject { ["taskId"] = "capture.longrun", ["resumeFrom"] = firstRunId }));
        Check(resume?.Error is null, $"续跑被接受（{resume?.Error}）");
        Check(ScenarioIo.Text(resume?.Data, "resumedFrom") == firstRunId, "回包带上 resumedFrom");
        var secondRunId = ScenarioIo.Text(resume?.Data, "runId");
        Check(secondRunId.Length > 0 && secondRunId != firstRunId, $"续跑另起一份台账（{secondRunId}）");

        var done = await WaitChainDoneAsync(Send, 25000);
        Check(ScenarioIo.Text(done, "chainStatus") == "Succeeded",
            $"续跑链跑完（{ScenarioIo.Text(done, "chainStatus")} {ScenarioIo.Text(done, "chainLastReason")}）");
        Check(ScenarioIo.Text(done, "lastStatus") == "Succeeded",
            $"续跑结论 Succeeded（{ScenarioIo.Text(done, "lastStatus")} {ScenarioIo.Text(done, "lastReason")}）");
        Check(ScenarioIo.Text(done, "resumeFrom") == firstRunId, "状态里能看到这次是续的");

        var ledger = await RunLedgerProbe.WaitAsync(secondRunId, l => l.HasEnd, 5000);
        var skipped = ledger?.Steps.Count(IsSkipped) ?? 0;
        Check(skipped == 5, $"新台账 5 条 skipped(completed)（{skipped}）");
        var executed = ledger?.Steps.Where(s => !IsSkipped(s)).ToArray() ?? Array.Empty<StepCheckpoint>();
        Check(executed.Length > 0 && executed[0].StepId.Contains("sample.5", StringComparison.Ordinal),
            $"第一步真正执行的是 sample.5（{executed.FirstOrDefault()?.StepId ?? "(空)"}）");
        Check(ledger?.HasEnd == true, "新台账有 run.end");
        await Send(Methods.Stop, null, 20000);
    }

    /// <summary>
    /// 一条龙串行：两段都跑完、采样期间状态一次不掉回 idle、两段各写一份台账、lastTask 是第二段。
    /// 掉回 idle 就是“跑一段停一下”，那是最容易被当成卡死的形态。
    /// </summary>
    private static async Task ChainSequenceAsync(ScenarioIo io)
    {
        Task<WireMessage?> Send(string method, JsonNode? data = null, int timeoutMs = 15000)
            => io.SendAsync(method, data, timeoutMs);
        void Check(bool ok, string name) => io.Check(ok, name);

        using var window = new TestWindow(640, 360);
        Console.WriteLine($"scenario: chain.sequence  test window=0x{window.Handle:X}");
        var since = DateTime.UtcNow;

        var start = await Send(Methods.StartTask, StartData(window, new JsonObject
        {
            ["chain"] = new JsonArray("capture.smoke", "capture.longrun"),
        }));
        Check(start?.Error is null, $"启动一条龙（{start?.Error}）");
        Check(ScenarioIo.Int(start?.Data, "chainLength") == 2, $"回包 chainLength=2（{ScenarioIo.Int(start?.Data, "chainLength")}）");
        var firstRunId = ScenarioIo.Text(start?.Data, "runId");

        var sawIdle = false;
        JsonNode? last = null;
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 20000)
        {
            last = (await Send(Methods.QueryState, null, 5000))?.Data;
            var chainStatus = ScenarioIo.Text(last, "chainStatus");
            if (chainStatus is "Succeeded" or "Failed" or "Canceled") break;
            // 末段收尾时状态先回 idle、链才转 Succeeded，这一拍不算“掉回 idle”——还有段没跑完才算。
            if (chainStatus == "Running" && ScenarioIo.Text(last, "state") == "idle"
                && ScenarioIo.Int(last, "chainIndex") < ScenarioIo.Int(last, "chainLength"))
            {
                sawIdle = true;
            }

            await Task.Delay(100);
        }

        Check(ScenarioIo.Text(last, "chainStatus") == "Succeeded",
            $"链跑完（{ScenarioIo.Text(last, "chainStatus")} {ScenarioIo.Text(last, "chainLastReason")}）");
        Check(!sawIdle, "采样期间状态一次都没掉回 idle");
        Check(ScenarioIo.Int(last, "chainIndex") == 2 && ScenarioIo.Int(last, "chainLength") == 2,
            $"进度收在 2/2（{ScenarioIo.Int(last, "chainIndex")}/{ScenarioIo.Int(last, "chainLength")}）");
        Check(ScenarioIo.Text(last, "lastTask") == "capture.longrun", $"lastTask 是第二段（{ScenarioIo.Text(last, "lastTask")}）");
        Check(ScenarioIo.Text(last, "lastStatus") == "Succeeded", $"lastStatus 是第二段的结论（{ScenarioIo.Text(last, "lastStatus")}）");

        var starts = RunLedgerProbe.StartsSince(since);
        Check(starts.Count >= 2, $"两段各写一份台账（{starts.Count} 份）");
        Check(starts.Select(s => s.RunId).Distinct().Count() == starts.Count, "两份台账的 runId 互不相同");
        Check(starts.Any(s => s.RunId == firstRunId && s.TaskId == "capture.smoke"), "第一段的 runId 就是回包里那个");
        Check(starts.Any(s => s.TaskId == "capture.longrun" && s.RunId != firstRunId), "第二段另起一份台账");
        await Send(Methods.Stop, null, 20000);
    }

    /// <summary>
    /// 段级失败策略：stop 立刻收摊（第三段不跑），continue 跳过后继续跑满三段并记 partial:1。
    /// 用 failAtStep 造确定性失败——靠偶发 no-frame 测策略等于没测。
    /// </summary>
    private static async Task ChainFailPolicyAsync(ScenarioIo io)
    {
        Task<WireMessage?> Send(string method, JsonNode? data = null, int timeoutMs = 15000)
            => io.SendAsync(method, data, timeoutMs);
        void Check(bool ok, string name) => io.Check(ok, name);

        using var window = new TestWindow(640, 360);
        Console.WriteLine($"scenario: chain.failpolicy  test window=0x{window.Handle:X}");

        JsonArray Chain() => new(
            "capture.smoke",
            new JsonObject { ["taskId"] = "capture.longrun", ["args"] = new JsonObject { ["failAtStep"] = 1 } },
            "capture.smoke");

        var stop = await Send(Methods.StartTask, StartData(window, new JsonObject { ["chain"] = Chain() }));
        Check(stop?.Error is null, $"启动一条龙 onFail=stop（{stop?.Error}）");
        var stopped = await WaitChainDoneAsync(Send, 20000);
        Check(ScenarioIo.Text(stopped, "chainStatus") == "Failed", $"链状态 Failed（{ScenarioIo.Text(stopped, "chainStatus")}）");
        var reason = ScenarioIo.Text(stopped, "chainLastReason");
        Check(reason.StartsWith("chain:capture.longrun:", StringComparison.Ordinal)
              && reason.Contains("selftest-fail:1", StringComparison.Ordinal), $"停下原因带段名（{reason}）");
        Check(ScenarioIo.Text(stopped, "lastTask") == "capture.longrun", $"停在第二段（{ScenarioIo.Text(stopped, "lastTask")}）");
        Check(ScenarioIo.Int(stopped, "chainIndex") == 2 && ScenarioIo.Int(stopped, "chainLength") == 3,
            $"进度停在 2/3（{ScenarioIo.Int(stopped, "chainIndex")}/{ScenarioIo.Int(stopped, "chainLength")}）");
        await Send(Methods.Stop, null, 20000);

        var cont = await Send(Methods.StartTask, StartData(window, new JsonObject
        {
            ["chain"] = Chain(),
            ["onFail"] = "continue",
        }));
        Check(cont?.Error is null, $"启动一条龙 onFail=continue（{cont?.Error}）");
        var progressed = await WaitChainDoneAsync(Send, 20000);
        Check(ScenarioIo.Text(progressed, "chainStatus") == "Succeeded",
            $"跳过后跑完（{ScenarioIo.Text(progressed, "chainStatus")}）");
        Check(ScenarioIo.Text(progressed, "chainLastReason") == "partial:1",
            $"链结论记 partial:1（{ScenarioIo.Text(progressed, "chainLastReason")}）");
        Check(ScenarioIo.Int(progressed, "chainIndex") == 3, $"跑满 3/3（{ScenarioIo.Int(progressed, "chainIndex")}）");
        Check(ScenarioIo.Text(progressed, "lastTask") == "capture.smoke", $"第三段确实跑了（{ScenarioIo.Text(progressed, "lastTask")}）");
        await Send(Methods.Stop, null, 20000);
    }

    private static async Task<JsonNode?> WaitStateAsync(
        Func<string, JsonNode?, int, Task<WireMessage?>> send, Func<JsonNode?, bool> until, int timeoutMs)
    {
        var watch = Stopwatch.StartNew();
        JsonNode? last = null;
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            last = (await send(Methods.QueryState, null, 5000))?.Data;
            if (until(last)) return last;
            await Task.Delay(120);
        }

        return last;
    }

    /// <summary>等链出结论，并且状态确实落了地（idle/paused）：紧接着的第二次 Start 不能被判 busy。</summary>
    private static async Task<JsonNode?> WaitChainDoneAsync(
        Func<string, JsonNode?, int, Task<WireMessage?>> send, int timeoutMs)
        => await WaitStateAsync(send, d =>
        {
            var chainStatus = ScenarioIo.Text(d, "chainStatus");
            var state = ScenarioIo.Text(d, "state");
            return chainStatus is "Succeeded" or "Failed" or "Canceled" && state is "idle" or "paused";
        }, timeoutMs);

    /// <summary>跳过步的判据与台账同口径：detail 里带注入标记（写法和 1-3 的 runs/*.jsonl 一致）。</summary>
    private static bool IsSkipped(StepCheckpoint step)
        => step.Detail is { } detail && detail.Contains("skipped(completed)", StringComparison.Ordinal);
}
