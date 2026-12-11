using System.Globalization;
using Microsoft.Data.Sqlite;
using XingYuan.Core.Gacha;

namespace XingYuan.Core.Storage;

// HistoryLedger 的统计与分页查询部分（与 HistoryLedger.cs 同一个 partial 类）。
// 拆文件的理由和 BusinessStore.Snapshot / BusinessStore.Latch 一样：单个文件超过 500 行以后
// 「提交/撤销的事务语义」就会被统计代码淹没。

public sealed partial class HistoryLedger
{
    private static HistorySummary SummarizeCore(SqliteConnection db, HistoryFilter? filter)
    {
        var (where, args) = BuildScope(filter);

        long total = 0;
        DateTimeOffset? earliest = null;
        DateTimeOffset? latest = null;
        using (var command = Command(db, null, "SELECT count(*), MIN(r.occurred_at), MAX(r.occurred_at)" + Join + where + ";", args))
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                total = reader.GetInt64(0);
                if (!reader.IsDBNull(1) && HistorySchema.TryParseUtc(reader.GetString(1), out var head)) earliest = head;
                if (!reader.IsDBNull(2) && HistorySchema.TryParseUtc(reader.GetString(2), out var tail)) latest = tail;
            }
        }

        if (total == 0) return new HistorySummary(0, [], [], [], null, null, null, 0, null, 0);
        var (median, mean, samples, gaps) = Gaps(db, filter);
        return new HistorySummary(
            total,
            Buckets(db, filter, "r.pool"),
            Buckets(db, filter, "r.item"),
            Buckets(db, filter, "r.rarity"),
            earliest,
            latest,
            median,
            gaps,
            mean,
            samples);
    }

    private static List<HistoryBucket> Buckets(SqliteConnection db, HistoryFilter? filter, string column)
    {
        var (where, args) = BuildScope(filter);
        var buckets = new List<HistoryBucket>();
        using var command = Command(
            db, null,
            $"SELECT {column}, count(*)" + Join + where + $" GROUP BY {column} ORDER BY count(*) DESC, {column} ASC;",
            args);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0)) continue;
            buckets.Add(new HistoryBucket(
                Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? string.Empty,
                reader.GetInt64(1)));
        }

        return buckets;
    }

    /// <summary>
    /// 间隔中位数、均值、样本数与缺口数：时间戳按升序捞回来在内存里扫一遍（10 万条一次顺序扫描）。
    /// 样本不足（没有连续片段）时中位数与均值都给 <c>null</c>，不给 0——0 会被读成「每次都抽在同一秒」。
    /// </summary>
    private static (double? Median, double? Mean, int Samples, int Gaps) Gaps(SqliteConnection db, HistoryFilter? filter)
    {
        var (where, args) = BuildScope(filter);
        var stamps = new List<DateTimeOffset>();
        using (var command = Command(db, null, "SELECT r.occurred_at" + Join + where + " ORDER BY r.occurred_at ASC;", args))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (!reader.IsDBNull(0) && HistorySchema.TryParseUtc(reader.GetString(0), out var at)) stamps.Add(at);
            }
        }

        var threshold = DefaultGapThreshold.TotalSeconds;
        var intervals = new List<double>(stamps.Count);
        var gaps = 0;
        for (var i = 1; i < stamps.Count; i++)
        {
            var seconds = (stamps[i] - stamps[i - 1]).TotalSeconds;
            // 同一时刻的多条（同秒合法多抽）既不是间隔也不是缺口。
            if (seconds <= 0) continue;
            if (seconds > threshold)
            {
                gaps++;
                continue;
            }

            intervals.Add(seconds);
        }

        if (intervals.Count == 0) return (null, null, 0, gaps);
        intervals.Sort();
        var middle = intervals.Count / 2;
        var median = intervals.Count % 2 == 1
            ? intervals[middle]
            : (intervals[middle - 1] + intervals[middle]) / 2.0;
        var sum = 0.0;
        foreach (var seconds in intervals) sum += seconds;
        return (median, sum / intervals.Count, intervals.Count, gaps);
    }

    private static HistoryPage QueryCore(SqliteConnection db, int offset, int limit, HistoryFilter? filter)
    {
        var (where, args) = BuildScope(filter);

        long total;
        using (var command = Command(db, null, "SELECT count(*)" + Join + where + ";", args))
        {
            total = Convert.ToInt64(command.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
        }

        var pageArgs = new List<(string Name, object Value)>(args) { ("$limit", limit), ("$offset", offset) };
        var rows = new List<HistoryRecordRow>(Math.Min(limit, 64));
        using (var command = Command(
                   db, null,
                   "SELECT r.id,r.batch_id,b.source_namespace,r.identity_key,r.pool,r.item,r.rarity,r.occurred_at,r.offset_minutes,r.precision" +
                   Join + where + " ORDER BY r.occurred_at DESC, r.id DESC LIMIT $limit OFFSET $offset;",
                   pageArgs))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var rarityValue = reader.GetInt32(6);
                var precisionValue = reader.GetInt32(9);
                rows.Add(new HistoryRecordRow(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    rarityValue is 3 or 4 or 5 ? (GachaRarity)rarityValue : GachaRarity.Unknown,
                    HistorySchema.TryParseUtc(reader.GetString(7), out var at) ? at : DateTimeOffset.MinValue,
                    reader.GetInt32(8),
                    precisionValue == (int)GachaTimePrecision.Minute ? GachaTimePrecision.Minute : GachaTimePrecision.Second));
            }
        }

        return new HistoryPage(total, offset, limit, rows);
    }

    /// <summary>撤销过滤 + 各筛选列 → <c>WHERE ...</c> 片段与参数。默认只算未撤销批次。</summary>
    private static (string Where, List<(string Name, object Value)> Args) BuildScope(HistoryFilter? filter)
    {
        var clauses = new List<string>(6);
        var args = new List<(string Name, object Value)>(5);
        if (filter is null || !filter.IncludeRevoked) clauses.Add("b.revoked_at IS NULL");
        if (filter is not null)
        {
            if (!string.IsNullOrEmpty(filter.Pool))
            {
                clauses.Add("r.pool = $pool");
                args.Add(("$pool", filter.Pool));
            }

            if (!string.IsNullOrEmpty(filter.Item))
            {
                clauses.Add("r.item = $item");
                args.Add(("$item", filter.Item));
            }

            if (filter.Rarity is { } rarity)
            {
                clauses.Add("r.rarity = $rarity");
                args.Add(("$rarity", (int)rarity));
            }

            if (filter.From is { } fromAt)
            {
                clauses.Add("r.occurred_at >= $from");
                args.Add(("$from", HistorySchema.FormatUtc(fromAt)));
            }

            if (filter.To is { } toAt)
            {
                clauses.Add("r.occurred_at <= $to");
                args.Add(("$to", HistorySchema.FormatUtc(toAt)));
            }
        }

        return clauses.Count == 0
            ? (string.Empty, args)
            : (" WHERE " + string.Join(" AND ", clauses), args);
    }

    /// <summary>
    /// 批次列表（写入时间倒序）。刻意不套 <see cref="HistoryFilter"/>：撤销入口要把「已撤销的批次」
    /// 也列出来，否则用户撤错之后在界面上就再也看不到那一条了。
    /// </summary>
    private static List<HistoryBatchRow> BatchesCore(SqliteConnection db, int limit)
    {
        var rows = new List<HistoryBatchRow>(Math.Min(limit, 32));
        using var command = Command(
            db, null,
            "SELECT batch_id, source_namespace, imported_at, record_count, revoked_at FROM history_batches " +
            "ORDER BY imported_at DESC, batch_id DESC LIMIT $limit;",
            new (string Name, object Value)[] { ("$limit", limit) });
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var importedAt = HistorySchema.TryParseUtc(reader.GetString(2), out var at) ? at : DateTimeOffset.MinValue;
            // revoked_at 有没有值才是「撤没撤销」的判据；时间戳读不出来照样算已撤销，只是显示不出时刻。
            var revoked = !reader.IsDBNull(4);
            var revokedAt = revoked && HistorySchema.TryParseUtc(reader.GetString(4), out var revokedValue)
                ? revokedValue
                : (DateTimeOffset?)null;
            rows.Add(new HistoryBatchRow(
                reader.GetString(0),
                reader.GetString(1),
                importedAt,
                reader.GetInt64(3),
                revoked,
                revokedAt));
        }

        return rows;
    }
}
