using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using XingYuan.Core.Gacha;
using XingYuan.Core.Ipc;
using XingYuan.Core.Storage;

namespace XingYuan.Worker;

/// <summary>
/// 3-4「2C」的协议形状：<c>HistorySummary</c> / <c>HistoryQuery</c> 的请求参数与回包 JSON 只在这一个文件里定义。
/// 形状留在这里而不是散进命令分发，理由和 <c>StateSnapshot</c> 一样：改协议只改一处，审 diff 也只审一处。
///
/// <para>
/// 请求（可选筛选两命令通用，缺省＝不筛）：
/// <c>pool</c>(string)、<c>item</c>(string)、<c>rarity</c>(3|4|5)、<c>from</c>/<c>to</c>(ISO-8601)、
/// <c>includeRevoked</c>(bool)。
/// <c>HistorySummary</c> 另收 <c>batchLimit</c>(1–200，缺省 20)；
/// <c>HistoryQuery</c> 另收 <c>offset</c>(≥0，缺省 0) 与 <c>limit</c>(1–500，缺省 100)。
/// </para>
///
/// <para>
/// 回包：<c>HistorySummary</c> → total / firstUtc / lastUtc / medianIntervalSeconds / meanIntervalSeconds /
/// intervalSamples / gapCount / gapThresholdSeconds / pools / poolsDropped / items / itemsDropped /
/// rarities / raritiesDropped / batches；<c>HistoryQuery</c> → total / offset / limit / rows。
/// 分布是 <c>{key,count}</c> 数组；批次是 <c>{batchId,sourceNamespace,importedAt,recordCount,revoked,revokedAt,revocable}</c>；
/// 行是 <c>{id,batchId,sourceNamespace,identityKey,pool,item,rarity,rarityName,occurredAt,offsetMinutes,precision}</c>。
/// </para>
///
/// <para>
/// 所有失败都是具名原因（<c>history-*</c> / <c>business-*</c>），一律走 <see cref="WireMessage.Reply"/> 的 error 字段。
/// </para>
/// </summary>
internal static class HistoryWire
{
    /// <summary>一次查询最多回多少行：4 MiB 帧上限下 500 行留了足够余量，超了直接回具名原因。</summary>
    internal const int MaxQueryLimit = 500;

    /// <summary>批次列表最多回多少条（撤销入口只需要最近这些）。</summary>
    internal const int MaxBatchLimit = 200;

    /// <summary>分布列表每种最多回多少个桶，超出的条数写进 <c>*Dropped</c>。</summary>
    private const int MaxBuckets = 500;

    private const int DefaultQueryLimit = 100;
    private const int DefaultBatchLimit = 20;

    /// <summary>回包留给帧头与 JSON 包装的余量：超了换具名原因，不让 PipeFraming 抛「message too large」。</summary>
    private const int PayloadBudget = Protocol.MaxMessageBytes - 64 * 1024;

    /// <summary>统计汇总（分母＝未撤销批次里通过筛选的记录）。</summary>
    public static WireMessage Summary(long requestId, JsonNode? data, HistoryApi api)
    {
        if (data is not null and not JsonObject) return WireMessage.Reply(requestId, false, "history-filter-invalid");
        var args = data as JsonObject;
        if (!TryFilter(args, out var filter, out var filterReason)) return WireMessage.Reply(requestId, false, filterReason);

        var batchLimit = DefaultBatchLimit;
        if (args?["batchLimit"] is { } batchNode)
        {
            if (!TryInt(batchNode, out var requested) || requested < 1 || requested > MaxBatchLimit)
            {
                return WireMessage.Reply(requestId, false, "history-summary-batch-limit-invalid");
            }

            batchLimit = requested;
        }

        // 库打不开时摘要为 null：原因原样上报（business-*），不在这里重新编一个。
        if (api.Summarize(filter) is not { } summary)
        {
            return WireMessage.Reply(requestId, false, api.Refusal ?? "business-store-unavailable");
        }

        var (pools, poolsDropped) = Buckets(summary.Pools);
        var (items, itemsDropped) = Buckets(summary.Items);
        var (rarities, raritiesDropped) = Buckets(summary.Rarities);
        var reply = new JsonObject
        {
            ["total"] = summary.Total,
            ["firstUtc"] = Stamp(summary.Earliest),
            ["lastUtc"] = Stamp(summary.Latest),
            ["medianIntervalSeconds"] = summary.MedianGapSeconds is { } median ? JsonValue.Create(median) : null,
            ["meanIntervalSeconds"] = summary.MeanGapSeconds is { } mean ? JsonValue.Create(mean) : null,
            ["intervalSamples"] = summary.IntervalSamples,
            ["gapCount"] = summary.GapCount,
            ["gapThresholdSeconds"] = (int)HistoryLedger.DefaultGapThreshold.TotalSeconds,
            ["pools"] = pools,
            ["poolsDropped"] = poolsDropped,
            ["items"] = items,
            ["itemsDropped"] = itemsDropped,
            ["rarities"] = rarities,
            ["raritiesDropped"] = raritiesDropped,
            ["batches"] = BatchList(api.Batches(batchLimit)),
        };

        return ExceedsBudget(reply)
            ? WireMessage.Reply(requestId, false, "history-summary-response-too-large")
            : WireMessage.Reply(requestId, true, null, reply);
    }

    /// <summary>分页查询：抽取时间倒序，跨页不跳行；<c>total</c> 是满足筛选的总条数，不是本页条数。</summary>
    public static WireMessage Query(long requestId, JsonNode? data, HistoryApi api)
    {
        if (data is not null and not JsonObject) return WireMessage.Reply(requestId, false, "history-filter-invalid");
        var args = data as JsonObject;
        if (!TryFilter(args, out var filter, out var filterReason)) return WireMessage.Reply(requestId, false, filterReason);

        var offset = 0;
        if (args?["offset"] is { } offsetNode && (!TryInt(offsetNode, out offset) || offset < 0))
        {
            return WireMessage.Reply(requestId, false, "history-query-offset-invalid");
        }

        var limit = DefaultQueryLimit;
        if (args?["limit"] is { } limitNode)
        {
            if (!TryInt(limitNode, out limit) || limit < 1)
            {
                return WireMessage.Reply(requestId, false, "history-query-limit-invalid");
            }

            if (limit > MaxQueryLimit)
            {
                return WireMessage.Reply(requestId, false, "history-query-limit-exceeded");
            }
        }

        if (api.Query(offset, limit, filter) is not { } page)
        {
            return WireMessage.Reply(requestId, false, api.Refusal ?? "business-store-unavailable");
        }

        var reply = new JsonObject
        {
            ["total"] = page.Total,
            ["offset"] = page.Offset,
            ["limit"] = page.Limit,
            ["rows"] = Rows(page.Rows),
        };
        return ExceedsBudget(reply)
            ? WireMessage.Reply(requestId, false, "history-query-response-too-large")
            : WireMessage.Reply(requestId, true, null, reply);
    }

    // ── 请求解析 ────────────────────────────────────────────────────────────

    private static bool TryFilter(JsonObject? args, out HistoryFilter filter, out string? reason)
    {
        filter = new HistoryFilter();
        reason = null;
        if (!TryText(args, "pool", out var pool))
        {
            reason = "history-filter-invalid";
            return false;
        }

        if (!TryText(args, "item", out var item))
        {
            reason = "history-filter-invalid";
            return false;
        }

        if (!TryRarity(args, out var rarity))
        {
            reason = "history-filter-rarity-invalid";
            return false;
        }

        if (!TryTime(args, "from", out var from) || !TryTime(args, "to", out var to))
        {
            reason = "history-filter-time-invalid";
            return false;
        }

        if (from is { } lower && to is { } upper && upper < lower)
        {
            reason = "history-filter-range-invalid";
            return false;
        }

        filter = new HistoryFilter
        {
            Pool = pool,
            Item = item,
            Rarity = rarity,
            From = from,
            To = to,
            IncludeRevoked = Flag(args, "includeRevoked"),
        };
        return true;
    }

    /// <summary>取字符串参数：缺省＝不筛（<c>true</c> + <c>null</c>）；类型不对才算错（<c>false</c>）。</summary>
    private static bool TryText(JsonObject? args, string key, out string? value)
    {
        value = null;
        if (args?[key] is not { } node) return true;
        if (node is not JsonValue json || !json.TryGetValue<string>(out var text)) return false;
        value = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        return true;
    }

    private static bool TryRarity(JsonObject? args, out GachaRarity? rarity)
    {
        rarity = null;
        if (args?["rarity"] is not { } node) return true;
        // 只认 3/4/5：把 Unknown 也放过会让筛选结果永远是空，用户看不出是自己填错了。
        if (!TryInt(node, out var raw) || raw is not (3 or 4 or 5)) return false;
        rarity = (GachaRarity)raw;
        return true;
    }

    private static bool TryTime(JsonObject? args, string key, out DateTimeOffset? at)
    {
        at = null;
        if (args?[key] is not { } node) return true;
        if (node is not JsonValue json || !json.TryGetValue<string>(out var text)) return false;
        if (string.IsNullOrWhiteSpace(text)) return true;
        // 与落库同一口径解析（缺偏移按 UTC 读，见 HistorySchema.TryParseUtc），不在这里另立一套规则。
        if (!HistorySchema.TryParseUtc(text.Trim(), out var value)) return false;
        at = value;
        return true;
    }

    private static bool Flag(JsonObject? args, string key)
        => args?[key] is JsonValue json && json.TryGetValue<bool>(out var flag) && flag;

    private static bool TryInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue json) return false;
        if (json.TryGetValue<int>(out var direct))
        {
            value = direct;
            return true;
        }

        return int.TryParse(json.ToJsonString().Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    // ── 回包构造 ────────────────────────────────────────────────────────────

    private static JsonNode? Stamp(DateTimeOffset? at)
        => at is { } value ? JsonValue.Create(HistorySchema.FormatUtc(value)) : null;

    private static (JsonArray Buckets, int Dropped) Buckets(IReadOnlyList<HistoryBucket> buckets)
    {
        var array = new JsonArray();
        var kept = 0;
        foreach (var bucket in buckets)
        {
            if (kept == MaxBuckets) break;
            array.Add(new JsonObject { ["key"] = bucket.Key, ["count"] = bucket.Count });
            kept++;
        }

        // 省略了多少个桶要说出来：静默截断会让人以为「就这么多卡池」。
        return (array, Math.Max(0, buckets.Count - kept));
    }

    private static JsonArray BatchList(IReadOnlyList<HistoryBatchRow> batches)
    {
        var array = new JsonArray();
        foreach (var batch in batches)
        {
            array.Add(new JsonObject
            {
                ["batchId"] = batch.BatchId,
                ["sourceNamespace"] = batch.SourceNamespace,
                // 库里时间戳读不出来（MinValue）回 null，不编一个 0001 年的时间给界面。
                ["importedAt"] = batch.ImportedAt == DateTimeOffset.MinValue
                    ? null
                    : JsonValue.Create(HistorySchema.FormatUtc(batch.ImportedAt)),
                ["recordCount"] = batch.RecordCount,
                ["revoked"] = batch.Revoked,
                ["revokedAt"] = Stamp(batch.RevokedAt),
                ["revocable"] = batch.Revocable,
            });
        }

        return array;
    }

    private static JsonArray Rows(IReadOnlyList<HistoryRecordRow> rows)
    {
        var array = new JsonArray();
        foreach (var row in rows)
        {
            array.Add(new JsonObject
            {
                ["id"] = row.Id,
                ["batchId"] = row.BatchId,
                ["sourceNamespace"] = row.SourceNamespace,
                ["identityKey"] = row.IdentityKey,
                ["pool"] = row.PoolId,
                ["item"] = row.ItemName,
                ["rarity"] = (int)row.Rarity,
                ["rarityName"] = row.Rarity.ToString(),
                ["occurredAt"] = HistorySchema.FormatUtc(row.OccurredAt),
                ["offsetMinutes"] = row.OffsetMinutes,
                ["precision"] = row.Precision == GachaTimePrecision.Minute ? "minute" : "second",
            });
        }

        return array;
    }

    private static bool ExceedsBudget(JsonObject reply)
        => Encoding.UTF8.GetByteCount(reply.ToJsonString()) > PayloadBudget;
}
