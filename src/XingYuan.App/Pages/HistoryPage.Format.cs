using System.Globalization;
using System.Windows.Media;

namespace XingYuan.App.Pages;

/// <summary>
/// 历史页的文案与格式化（与 <c>HistoryPage.xaml.cs</c> 同一个 partial 类）。
/// 拆出来的理由和 <c>SettingsPage.Accounts.cs</c> 一样：页面本体管「读、算、画」，
/// 把「怎么把结果说成一句中文」集中在一处，改文案不用在事件处理里翻。
/// </summary>
public partial class HistoryPage
{
    /// <summary>取主题画刷：只承认 Themes 里已有的键（新增键会让 verify-themes 报悬空引用）。</summary>
    private Brush Paint(string key) => (Brush)FindResource(key);

    private static string DescribePreview(int fresh, int duplicates, int conflicts, int review)
    {
        var parts = new List<string> { $"可导入 {fresh} 条" };
        if (duplicates > 0) parts.Add($"本次文件内重复 {duplicates} 条（不入库）");
        if (conflicts > 0) parts.Add($"同编号但字段不一致 {conflicts} 条（不入库，留证据）");
        if (review > 0) parts.Add($"待核对 {review} 条（不入库）");
        return string.Join("；", parts) + "。";
    }

    private static string Number(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static string RarityLabel(string key) => key switch
    {
        "5" => "5★",
        "4" => "4★",
        "3" => "3★",
        _ => key,
    };

    /// <summary>分布一行：按条数取前 6 个桶，剩下的只说还有多少项，不静默省略。</summary>
    private static string BucketLine(IReadOnlyList<MainWindow.HistoryBucketInfo> buckets, int dropped, Func<string, string> label)
    {
        if (buckets.Count == 0) return "还没有数据";
        var parts = buckets.Take(6).Select(bucket => $"{label(bucket.Key)} ×{Number(bucket.Count)}").ToList();
        var hidden = buckets.Count - 6 + Math.Max(0, dropped);
        if (hidden > 0) parts.Add($"另有 {hidden} 项");
        return string.Join(" · ", parts);
    }

    private static string Coverage(DateTimeOffset? first, DateTimeOffset? last)
    {
        if (first is not { } start || last is not { } end) return "还没有记录";
        var span = end - start;
        var spanText = span.TotalDays >= 1
            ? $"跨度 {Number((long)span.TotalDays)} 天"
            : $"跨度 {Number((long)span.TotalHours)} 小时";
        return $"{Local(start)} → {Local(end)}（本地时间，{spanText}）";
    }

    private static string Interval(MainWindow.HistorySummaryInfo summary)
    {
        // 样本不足时服务给的是 null，不是 0：0 会被读成「每次都抽在同一秒」。
        if (summary.MedianIntervalSeconds is not { } median) return "样本不足（至少要有 2 条相邻记录才谈得上间隔）";
        var mean = summary.MeanIntervalSeconds is { } value ? $"{value:F1} 秒" : "--";
        return $"中位 {median:F1} 秒 · 均值 {mean} · 样本 {Number(summary.IntervalSamples)} 段";
    }

    private static string BatchLine(MainWindow.HistoryBatchInfo batch)
    {
        var when = batch.ImportedAt is { } at ? Local(at) : "--";
        var state = batch.Revoked ? " · 已撤销" : string.Empty;
        return $"{when} · {batch.SourceNamespace} · {Number(batch.RecordCount)} 条{state}";
    }

    private static string RowLine(MainWindow.HistoryRowInfo row)
    {
        var local = row.OccurredAt == DateTimeOffset.MinValue
            ? "--"
            : Local(row.OccurredAt.ToOffset(TimeSpan.FromMinutes(row.OffsetMinutes)));
        return $"{local} · {row.RarityName} {row.Item} · {row.Pool}";
    }

    private static string Local(DateTimeOffset at)
        => at.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>解析层的具名原因 → 中文（与 UiText.FailReason 分开：那一份管任务，这一份管文件）。</summary>
    private static string Describe(string reason)
    {
        var colon = reason.IndexOf(':');
        var head = colon > 0 ? reason[..colon] : reason;
        var tail = colon > 0 ? reason[(colon + 1)..] : string.Empty;
        return head switch
        {
            "parse-empty" => "内容为空",
            "parse-too-large" => "内容超过 16 MiB 上限",
            "parse-too-many-rows" => "行数超过 10 万条上限",
            "parse-json-invalid" => "JSON 语法错",
            "parse-json-depth" => "JSON 嵌套太深（上限 16 层）",
            "parse-unsupported-version" => "不是 xingyuan.gacha/1 这一版",
            "parse-missing-field" => $"缺字段 {tail}",
            "parse-bad-time" => "时间读不出来",
            "timezone-missing" => "时间没带时区",
            "parse-bad-rarity" => "稀有度不是 3 / 4 / 5",
            "identity-ambiguous" => "来源没给编号，身份不明",
            "duplicate-conflict" => "同编号但字段不一致",
            _ => reason,
        };
    }
}
