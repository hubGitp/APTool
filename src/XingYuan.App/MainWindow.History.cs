using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using XingYuan.App.Pages;
using XingYuan.Core.Ipc;
using XingYuan.Core.Storage;
// App 的页与 Core 的分页结果同名，这里给页面起个别名，免得每处都要写全限定名。
using HistoryView = XingYuan.App.Pages.HistoryPage;

namespace XingYuan.App;

/// <summary>
/// 3-4「2C」历史页的窗口侧接线：统计汇总 / 分页查询 / 撤销 / 分块暂存上传。
///
/// <para>
/// 分工与 <c>MainWindow.Accounts.cs</c> 一致：判定链在 Core 与 Worker，这里只做三件事——
/// 把页面的筛选条件拼成出站 JSON、把回包解析成页面能画的形状、把具名原因翻成中文。
/// 页面（<see cref="XingYuan.App.Pages.HistoryPage"/>）里不出现 JSON 键名，也不出现英文原因。
/// </para>
///
/// <para>
/// 迟到回包由已有的三道闸门处理，这里不另造一套：<see cref="MainWindow.RequestAsync"/> 先按请求 ID
/// 登记（<c>TrackReplyGeneration</c>），回包到达时 <c>ShouldDropReply</c> 按档案代次丢弃过期结果，
/// 超时则返回 <c>null</c>——「没回话」和「回了个失败」在这里是两种不同的结果。
/// </para>
/// </summary>
public partial class MainWindow
{
    /// <summary>一次查询最多要多少行（与 Worker 侧 HistoryWire.MaxQueryLimit 同一个口径，超了服务会用具名原因拒绝）。</summary>
    internal const int MaxHistoryPageSize = 500;

    /// <summary>历史页实例；MainWindow.xaml 里没有声明它，首次进页时才挂进 PageHost。</summary>
    private HistoryView? _historyPage;

    /// <summary>历史页（懒创建：不进这一页就不实例化，也就不去读库）。</summary>
    internal HistoryView HistoryPageView => _historyPage ??= CreateHistoryPage();

    private HistoryView CreateHistoryPage()
    {
        var page = new HistoryView { Visibility = Visibility.Collapsed, Host = this };
        PageHost.Children.Add(page);
        _historyPage = page;
        return page;
    }

    // ===== 页面用的结果形状 =====

    /// <summary>一个导入批次（撤销入口用）。</summary>
    internal sealed record HistoryBatchInfo(
        string BatchId,
        string SourceNamespace,
        DateTimeOffset? ImportedAt,
        long RecordCount,
        bool Revoked,
        bool Revocable);

    /// <summary>分布里的一个桶（卡池 / 物品 / 稀有度）。</summary>
    internal sealed record HistoryBucketInfo(string Key, long Count);

    /// <summary>
    /// 统计卡要显示的一切。<see cref="Error"/> 非空表示这次没拿到数据（别拿 0 当结果画出来）。
    /// 间隔中位数/均值在样本不足时是 <c>null</c>，页面显示「样本不足」而不是 0 秒。
    /// </summary>
    internal sealed record HistorySummaryInfo(
        long Total,
        IReadOnlyList<HistoryBatchInfo> Batches,
        IReadOnlyList<HistoryBucketInfo> Pools,
        IReadOnlyList<HistoryBucketInfo> Items,
        IReadOnlyList<HistoryBucketInfo> Rarities,
        int PoolsDropped,
        int ItemsDropped,
        int RaritiesDropped,
        DateTimeOffset? FirstUtc,
        DateTimeOffset? LastUtc,
        double? MedianIntervalSeconds,
        double? MeanIntervalSeconds,
        int IntervalSamples,
        int GapCount,
        int GapThresholdSeconds,
        string? Error)
    {
        /// <summary>这次没拿到数据：只带具名原因，其余全是空值。</summary>
        internal static HistorySummaryInfo Failed(string error) => new(
            0, [], [], [], [], 0, 0, 0, null, null, null, null, 0, 0, 0, error);
    }

    /// <summary>查询回包里的一行。</summary>
    internal sealed record HistoryRowInfo(
        long Id,
        string BatchId,
        string SourceNamespace,
        string Pool,
        string Item,
        int Rarity,
        string RarityName,
        DateTimeOffset OccurredAt,
        int OffsetMinutes,
        string Precision);

    /// <summary>一页查询结果。<see cref="Total"/> 是满足筛选的总条数，不是本页条数。</summary>
    internal sealed record HistoryPageInfo(long Total, int Offset, int Limit, IReadOnlyList<HistoryRowInfo> Rows, string? Error);

    /// <summary>筛选条件 → 出站 JSON 的唯一入口（统计与查询共用同一套键名）。</summary>
    internal sealed record HistoryQueryArgs(
        string? Pool,
        string? Item,
        int? Rarity,
        DateTimeOffset? From,
        DateTimeOffset? To,
        bool IncludeRevoked)
    {
        /// <summary>不筛。</summary>
        internal static readonly HistoryQueryArgs Empty = new(null, null, null, null, null, false);

        internal JsonObject ToJson()
        {
            var args = new JsonObject();
            if (!string.IsNullOrWhiteSpace(Pool)) args["pool"] = Pool.Trim();
            if (!string.IsNullOrWhiteSpace(Item)) args["item"] = Item.Trim();
            if (Rarity is { } rarity) args["rarity"] = rarity;
            if (From is { } from) args["from"] = HistorySchema.FormatUtc(from);
            if (To is { } to) args["to"] = HistorySchema.FormatUtc(to);
            if (IncludeRevoked) args["includeRevoked"] = true;
            return args;
        }
    }

    /// <summary>一次导入的结论。<see cref="Reason"/> 只在失败时非空。</summary>
    internal sealed record HistoryImportOutcome(
        bool Ok,
        string? BatchId,
        string Status,
        int Written,
        int Skipped,
        string? Reason)
    {
        internal static HistoryImportOutcome Fail(string reason) => new(false, null, "Rejected", 0, 0, reason);
    }

    // ===== 查询 =====

    /// <summary>统计汇总（含批次列表）。失败不抛：返回带具名原因的 <see cref="HistorySummaryInfo"/>。</summary>
    internal async Task<HistorySummaryInfo> RequestHistorySummaryAsync(HistoryQueryArgs filter, int batchLimit = 20)
    {
        if (!IsStarted) return HistorySummaryInfo.Failed("service-not-started");
        var args = filter.ToJson();
        args["batchLimit"] = Math.Clamp(batchLimit, 1, 200);

        var reply = await RequestAsync(Methods.HistorySummary, args, TimeSpan.FromSeconds(10));
        if (reply is null) return HistorySummaryInfo.Failed("history-summary-timeout");
        if (reply.Error is not null) return HistorySummaryInfo.Failed(reply.Error);
        return ParseSummary(reply.Data);
    }

    /// <summary>分页查询。失败不抛：返回 <c>Rows</c> 为空、带具名原因的 <see cref="HistoryPageInfo"/>。</summary>
    internal async Task<HistoryPageInfo> RequestHistoryQueryAsync(HistoryQueryArgs filter, int offset, int limit)
    {
        var safeOffset = Math.Max(0, offset);
        var safeLimit = Math.Clamp(limit, 1, MaxHistoryPageSize);
        if (!IsStarted) return new HistoryPageInfo(0, safeOffset, safeLimit, [], "service-not-started");

        var args = filter.ToJson();
        args["offset"] = safeOffset;
        args["limit"] = safeLimit;

        var reply = await RequestAsync(Methods.HistoryQuery, args, TimeSpan.FromSeconds(10));
        if (reply is null) return new HistoryPageInfo(0, safeOffset, safeLimit, [], "history-query-timeout");
        if (reply.Error is not null) return new HistoryPageInfo(0, safeOffset, safeLimit, [], reply.Error);
        return ParsePage(reply.Data, safeOffset, safeLimit);
    }

    /// <summary>撤销一批：返回 <c>null</c> 表示成功，否则是具名原因（中文化交给 <see cref="HistoryReason"/>）。</summary>
    internal async Task<string?> RevokeHistoryBatchAsync(string batchId)
    {
        if (!IsStarted) return "service-not-started";
        if (string.IsNullOrWhiteSpace(batchId)) return "history-batch-invalid";
        var reply = await RequestAsync(
            Methods.HistoryRevoke, new JsonObject { ["batchId"] = batchId }, TimeSpan.FromSeconds(10));
        if (reply is null) return "history-revoke-timeout";
        return reply.Error;
    }

    // ===== 分块暂存上传 =====

    /// <summary>
    /// 一次导入：把整份载荷按 512 KiB 切块暂存（首块带令牌：条数 + 摘要 + 来源命名空间），
    /// 末块之后立刻提交；任何一步失败、超时或用户取消都补一条 <c>HistoryAbort</c>，
    /// 绝不给 Worker 留半份暂存（暂存不是存档，留下就变成了下一个档案的无主块）。
    /// </summary>
    /// <param name="payload">整批载荷文本（App 侧已拼成规范 JSON v1，条数＝<paramref name="expectedCount"/>）。</param>
    /// <param name="token">取消令牌：取消时补 Abort 并回 <c>history-import-cancelled</c>。</param>
    internal async Task<HistoryImportOutcome> UploadHistoryAsync(
        string payload,
        string sourceNamespace,
        int expectedCount,
        Action<int, int>? onChunk,
        CancellationToken token)
    {
        if (!IsStarted) return HistoryImportOutcome.Fail("service-not-started");
        if (string.IsNullOrEmpty(payload) || expectedCount <= 0) return HistoryImportOutcome.Fail("history-batch-empty");

        var chunks = SplitChunks(payload, HistoryStaging.MaxChunkBytes);
        var digest = HistoryStaging.DigestOf(payload);
        var batchId = NewBatchId();

        for (var index = 0; index < chunks.Count; index++)
        {
            if (token.IsCancellationRequested)
            {
                await AbortHistoryAsync();
                return HistoryImportOutcome.Fail("history-import-cancelled");
            }

            var args = new JsonObject
            {
                ["batchId"] = batchId,
                ["chunkIndex"] = index,
                ["payload"] = chunks[index],
            };
            if (index == 0)
            {
                // 令牌只挂在首块上：之后各块靠「序号 + 会话」对上，改一个字段就等于换了批次。
                args["expectedCount"] = expectedCount;
                args["digest"] = digest;
                args["sourceNamespace"] = sourceNamespace;
            }

            var staged = await RequestAsync(Methods.HistoryStage, args, TimeSpan.FromSeconds(15));
            if (staged is null)
            {
                await AbortHistoryAsync();
                return HistoryImportOutcome.Fail("history-stage-timeout");
            }

            if (staged.Error is not null)
            {
                await AbortHistoryAsync();
                return HistoryImportOutcome.Fail(staged.Error);
            }

            onChunk?.Invoke(index + 1, chunks.Count);
        }

        var commit = await RequestAsync(
            Methods.HistoryCommit, new JsonObject { ["batchId"] = batchId }, TimeSpan.FromSeconds(30));
        if (commit is null)
        {
            await AbortHistoryAsync();
            return HistoryImportOutcome.Fail("history-commit-timeout");
        }

        if (commit.Error is not null)
        {
            // 终局拒绝时 Worker 已经清掉暂存；这里再补一条 Abort 只是把「别留着」说满。
            await AbortHistoryAsync();
            return HistoryImportOutcome.Fail(commit.Error);
        }

        return new HistoryImportOutcome(
            true,
            batchId,
            Text(commit.Data?["status"]) ?? "Committed",
            (int)Long(commit.Data?["written"]),
            (int)Long(commit.Data?["skipped"]),
            null);
    }

    /// <summary>丢弃当前暂存（取消、提交失败、页面卸载都走它）。失败只留一行日志。</summary>
    internal async Task AbortHistoryAsync()
    {
        if (!IsStarted) return;
        var reply = await RequestAsync(Methods.HistoryAbort, null, TimeSpan.FromSeconds(5));
        if (reply?.Error is { Length: > 0 } reason) Append($"丢弃历史暂存失败：{reason}");
    }

    /// <summary>
    /// 按 UTF-8 字节切块：每块 ≤ <paramref name="maxBytes"/>，绝不切开代理对
    /// （切开了会在管道里变成 U+FFFD，末块摘要核对必然失败）。
    /// </summary>
    internal static List<string> SplitChunks(string payload, int maxBytes)
    {
        var chunks = new List<string>();
        var limit = Math.Max(1, maxBytes);
        var builder = new StringBuilder();
        var bytes = 0;
        for (var i = 0; i < payload.Length; i++)
        {
            var current = payload[i];
            if (char.IsHighSurrogate(current) && i + 1 < payload.Length && char.IsLowSurrogate(payload[i + 1]))
            {
                if (bytes + 4 > limit && builder.Length > 0)
                {
                    chunks.Add(builder.ToString());
                    builder.Clear();
                    bytes = 0;
                }

                builder.Append(current).Append(payload[i + 1]);
                bytes += 4;
                i++;
                continue;
            }

            var size = current < 0x80 ? 1 : current < 0x800 ? 2 : 3;
            if (bytes + size > limit && builder.Length > 0)
            {
                chunks.Add(builder.ToString());
                builder.Clear();
                bytes = 0;
            }

            builder.Append(current);
            bytes += size;
        }

        if (builder.Length > 0) chunks.Add(builder.ToString());
        // 空载荷不该走到这里（调用方已拦），兜底给一块空的，免得 Commit 前一块都没暂存。
        if (chunks.Count == 0) chunks.Add(string.Empty);
        return chunks;
    }

    /// <summary>批次 ID：只允许字母数字与 <c>-</c>（Worker 的暂存层会拿它当目录名，形状不合直接拒绝）。</summary>
    private static string NewBatchId() => "hist-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)
        + "-" + Guid.NewGuid().ToString("N")[..8];

    // ===== 回包解析 =====

    private static HistorySummaryInfo ParseSummary(JsonNode? data)
    {
        if (data is null) return HistorySummaryInfo.Failed("history-summary-empty");
        return new HistorySummaryInfo(
            Long(data["total"]),
            ParseBatches(data["batches"]),
            ParseBuckets(data["pools"]),
            ParseBuckets(data["items"]),
            ParseBuckets(data["rarities"]),
            (int)Long(data["poolsDropped"]),
            (int)Long(data["itemsDropped"]),
            (int)Long(data["raritiesDropped"]),
            Time(data["firstUtc"]),
            Time(data["lastUtc"]),
            Number(data["medianIntervalSeconds"]),
            Number(data["meanIntervalSeconds"]),
            (int)Long(data["intervalSamples"]),
            (int)Long(data["gapCount"]),
            (int)Long(data["gapThresholdSeconds"]),
            null);
    }

    private static HistoryPageInfo ParsePage(JsonNode? data, int offset, int limit)
    {
        if (data is null) return new HistoryPageInfo(0, offset, limit, [], "history-query-empty");
        var rows = new List<HistoryRowInfo>();
        if (data["rows"] is JsonArray array)
        {
            foreach (var entry in array)
            {
                if (entry is not JsonObject item) continue;
                rows.Add(new HistoryRowInfo(
                    Long(item["id"]),
                    Text(item["batchId"]) ?? string.Empty,
                    Text(item["sourceNamespace"]) ?? string.Empty,
                    Text(item["pool"]) ?? string.Empty,
                    Text(item["item"]) ?? string.Empty,
                    (int)Long(item["rarity"]),
                    Text(item["rarityName"]) ?? "--",
                    Time(item["occurredAt"]) ?? DateTimeOffset.MinValue,
                    (int)Long(item["offsetMinutes"]),
                    Text(item["precision"]) ?? "second"));
            }
        }

        return new HistoryPageInfo(Long(data["total"]), offset, limit, rows, null);
    }

    private static List<HistoryBatchInfo> ParseBatches(JsonNode? node)
    {
        var batches = new List<HistoryBatchInfo>();
        if (node is not JsonArray array) return batches;
        foreach (var entry in array)
        {
            if (entry is not JsonObject item) continue;
            if (Text(item["batchId"]) is not { Length: > 0 } batchId) continue;
            batches.Add(new HistoryBatchInfo(
                batchId,
                Text(item["sourceNamespace"]) ?? "--",
                Time(item["importedAt"]),
                Long(item["recordCount"]),
                Flag(item["revoked"]),
                Flag(item["revocable"])));
        }

        return batches;
    }

    private static List<HistoryBucketInfo> ParseBuckets(JsonNode? node)
    {
        var buckets = new List<HistoryBucketInfo>();
        if (node is not JsonArray array) return buckets;
        foreach (var entry in array)
        {
            if (entry is not JsonObject item) continue;
            if (Text(item["key"]) is not { Length: > 0 } key) continue;
            buckets.Add(new HistoryBucketInfo(key, Long(item["count"])));
        }

        return buckets;
    }

    private static string? Text(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<string>(out var text)) return text;
        var raw = value.ToJsonString();
        return raw.Length > 1 && raw[0] == '"' ? raw[1..^1] : raw;
    }

    private static long Long(JsonNode? node)
    {
        if (node is not JsonValue value) return 0;
        if (value.TryGetValue<long>(out var number)) return number;
        return long.TryParse(value.ToJsonString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;
    }

    private static double? Number(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<double>(out var number)) return number;
        return double.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static DateTimeOffset? Time(JsonNode? node)
    {
        if (Text(node) is not { Length: > 0 } text) return null;
        return DateTimeOffset.TryParse(
            text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    private static bool Flag(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    /// <summary>
    /// 历史库的具名原因 → 中文短句。界面只显示这里的结果，不显示后台原文；
    /// 带参数的原因（<c>history-commit-parse-failed:parse-json-invalid</c>）按冒号前半段匹配。
    /// </summary>
    internal static string HistoryReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return "未知原因";
        var text = reason.Trim();
        var colon = text.IndexOf(':');
        var head = colon > 0 ? text[..colon] : text;
        var tail = colon > 0 ? text[(colon + 1)..] : string.Empty;
        return head switch
        {
            "service-not-started" => "服务没在跑，先点「启动服务」",
            "history-summary-timeout" or "history-query-timeout" or "history-stage-timeout"
                or "history-commit-timeout" or "history-revoke-timeout" => "服务没有回话（超时），这次结果未知",
            "history-summary-empty" or "history-query-empty" => "服务没回数据",
            "history-summary-batch-limit-invalid" => "批次列表条数超出范围（1–200）",
            "history-summary-response-too-large" or "history-query-response-too-large" =>
                "回包太大，先加筛选条件再看",
            "history-query-limit-invalid" or "history-query-limit-exceeded" => "每页条数超出范围（1–500）",
            "history-query-offset-invalid" => "翻页位置不合法",
            "history-filter-invalid" => "筛选条件的形状不对",
            "history-filter-rarity-invalid" => "稀有度只认 3 / 4 / 5",
            "history-filter-time-invalid" => "时间筛选读不出来，要用带时区的 ISO-8601（如 2026-12-11T08:00:00+08:00）",
            "history-filter-range-invalid" => "时间区间的起点晚于终点",
            "history-batch-invalid" => "批次 ID 不合法",
            "history-batch-missing" => "没有这个批次，列表可能已经过期",
            "history-batch-conflict" => "这个批次 ID 已经用在不同内容上，重新点一次导入",
            "history-batch-empty" => "这批里没有可写入的记录",
            "history-record-invalid" => "有记录的卡池或物品为空，整批被拒",
            "history-revoke-failed" => "撤销失败，历史库可能被占用",
            "history-commit-failed" => "写入失败，历史库可能被占用",
            "history-commit-digest-mismatch" => "上传内容与声明摘要对不上，请重新导入",
            "history-commit-count-mismatch" => "上传条数与声明条数对不上，请重新导入",
            "history-commit-declaration-invalid" => "批次声明不完整（条数或摘要缺失）",
            "history-commit-need-review" => "还有没通过解析的行，先修文件再导入",
            "history-commit-parse-failed" => $"导入内容解析失败（{tail}）",
            "history-stage-too-large" => "单块超过 512 KiB 或整批超过 64 MiB",
            "history-stage-empty" => "暂存块是空的",
            "history-stage-index-gap" => "暂存块跳号，这次导入已中止",
            "history-stage-index-duplicate" => "同一块被重复上传，这次导入已中止",
            "history-stage-scope-mismatch" => "档案或服区在导入过程中变了，这次导入已中止",
            "history-stage-session-closed" => "导入会话已关闭（超时或断连），请重新导入",
            "history-stage-io-failed" => "暂存写盘失败，检查磁盘与权限",
            "history-import-cancelled" => "已取消这次导入",
            "ocr-unavailable" => "未安装识别组件",
            _ when head.StartsWith("business-", StringComparison.Ordinal) => $"历史库打不开（{text}）",
            _ => text,
        };
    }
}
