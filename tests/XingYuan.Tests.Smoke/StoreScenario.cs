using System.Text.Json.Nodes;
using XingYuan.Core.Ipc;
using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;

// 1-9 的集成门禁：Worker 是不是真的跑在 SQLite 上、续跑语义还有没有跟 JSONL 一致、
// 新 run 还会不会继续写 JSONL。三条都只看外部可见的东西（状态快照 + 磁盘 + 续跑结论）。
internal static class StoreScenario
{
    // WorkerHost 的 dataDirectory 是 %LOCALAPPDATA%\XingYuan\worker，库与旧台账就在它下面。
    private static string DataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XingYuan", "worker");

    private static string DbPath => Path.Combine(DataDir, "runs.db");

    internal static async Task RunAsync(ScenarioIo io)
    {
        Task<WireMessage?> Send(string method, JsonNode? data = null, int timeoutMs = 15000)
            => io.SendAsync(method, data, timeoutMs);
        void Check(bool ok, string name) => io.Check(ok, name);

        using var window = new TestWindow(640, 360);
        Console.WriteLine($"scenario: store.sqlite  test window=0x{window.Handle:X}");

        // 1) 存储自述：跑的确实是 SQLite，且没有降级（降级必须能被外部看见，这条就是它的门禁）。
        var state = (await Send(Methods.QueryState))?.Data;
        Check(ScenarioIo.Text(state, "runStore") == RunLedgerKinds.Sqlite,
            $"Worker 跑在 SQLite 上（runStore={ScenarioIo.Text(state, "runStore")}）");
        Check(ScenarioIo.Text(state, "storageFallback").Length == 0,
            $"没有回退 JSONL（storageFallback={ScenarioIo.Text(state, "storageFallback")}）");
        Check(File.Exists(DbPath), $"库文件存在：{DbPath}");

        // 2) 跑到 sample.3 失败：台账里该有 3 条成功检查点，并出现在可续列表里。
        var first = await Send(Methods.StartTask, ChainScenarios.StartData(window, new JsonObject
        {
            ["taskId"] = "capture.longrun",
            ["failAtStep"] = 3,
        }));
        Check(first?.Error is null, $"启动第一次（{first?.Error}）");
        var firstRunId = ScenarioIo.Text(first?.Data, "runId");

        var failed = await WaitAsync(Send, d => ScenarioIo.Text(d, "lastStatus") == "Failed", 8000);
        Check(ScenarioIo.Text(failed, "lastStatus") == "Failed",
            $"第一次按失败收尾（{ScenarioIo.Text(failed, "lastReason")}）");

        var resumable = failed?["resumableRuns"] as JsonArray;
        var top = resumable?[0] as JsonObject;
        Check(ScenarioIo.Text(top, "runId") == firstRunId, $"可续列表第一条就是刚才那次（{ScenarioIo.Text(top, "runId")}）");
        Check(ScenarioIo.Int(top, "doneSteps") == 3, $"检查点 3 步（{ScenarioIo.Int(top, "doneSteps")}）");
        Check(top?["hasEnd"]?.GetValue<bool>() == true, "第一次是正常收尾的失败（hasEnd=true）");

        // 3) 新 run 只进库：同名的 JSONL 文件不该再出现（JSONL 已退成导入源与回退通道）。
        var legacyFile = Path.Combine(DataDir, "runs", $"{firstRunId}.jsonl");
        Check(!File.Exists(legacyFile), $"SQLite 下不再写 JSONL（{Path.GetFileName(legacyFile)} 不存在）");

        // 4) 续跑：跳过的 3 步必须记成 skipped(completed)，真正执行从 sample.3 开始。
        var resume = await Send(Methods.StartTask, ChainScenarios.StartData(window, new JsonObject
        {
            ["taskId"] = "capture.longrun",
            ["resumeFrom"] = firstRunId,
        }));
        Check(resume?.Error is null, $"续跑被接受（{resume?.Error}）");
        Check(ScenarioIo.Text(resume?.Data, "resumedFrom") == firstRunId, "回包带上 resumedFrom");
        var secondRunId = ScenarioIo.Text(resume?.Data, "runId");

        var done = await WaitAsync(Send, d => ScenarioIo.Text(d, "chainStatus") == "Succeeded", 25000);
        Check(ScenarioIo.Text(done, "lastStatus") == "Succeeded",
            $"续跑结论 Succeeded（{ScenarioIo.Text(done, "lastStatus")} {ScenarioIo.Text(done, "lastReason")}）");
        Check(ScenarioIo.Text(done, "resumeFrom") == firstRunId, "状态里能看到这次是续的");

        // 续跑台账：跳过 3 步、且有 run.end。走探针的只读连接，
        // 不在 Worker 活着时对生产库做一次 WAL checkpoint（那会短暂挡住写入）。
        var ledger = await RunLedgerProbe.WaitAsync(secondRunId, l => l.HasEnd, 5000);
        var fromDb = RunLedgerProbe.TryLoad(secondRunId, out _) && RunLedgerProbe.LastSource == RunLedgerKinds.Sqlite;
        Check(fromDb, $"续跑台账读的是库不是文件（source={RunLedgerProbe.LastSource}）");
        var skipped = ledger?.Steps.Count(s => s.Detail is { } d && d.Contains("skipped", StringComparison.Ordinal)) ?? -1;
        Check(skipped == 3, $"续跑台账 3 条 skipped(completed)（{skipped}）");
        var executed = ledger?.Steps.FirstOrDefault(s => s.Detail is null || !s.Detail.Contains("skipped", StringComparison.Ordinal));
        Check(executed?.StepId.Contains("sample.3", StringComparison.Ordinal) == true,
            $"第一步真正执行的是 sample.3（{executed?.StepId}）");
        Check(ledger?.HasEnd == true, "续跑台账有 run.end");

        var stop = await Send(Methods.Stop, null, 20000);
        Check(stop?.Error is null, $"Stop 收尾（{stop?.Error}）");
    }

    /// <summary>轮询 QueryState 直到条件成立；超时返回最后一次状态（断言里带原因，不静默通过）。</summary>
    private static async Task<JsonNode?> WaitAsync(
        Func<string, JsonNode?, int, Task<WireMessage?>> send, Func<JsonNode?, bool> until, int timeoutMs)
    {
        JsonNode? last = null;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            last = (await send(Methods.QueryState, null, 5000))?.Data;
            if (until(last)) return last;
            await Task.Delay(100);
        }

        return last;
    }
}
