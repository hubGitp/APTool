using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using XingYuan.Core.Gacha;
using XingYuan.Core.Hosting;

namespace XingYuan.App.Pages;

/// <summary>
/// 历史记录（3-4「2C」）：导入 → 预览 → 保存，筛选与分页浏览，统计卡，批次撤销。
///
/// <para>
/// 这里只做「把文件读成文本、把结论画出来、把按钮接上」：判定链全在 Core（<c>GachaParser</c> /
/// <c>GachaDedupe</c>）与 Worker（暂存核对、单事务发布）。具名原因一律经 <see cref="MainWindow.HistoryReason"/>
/// 翻成中文，页面里不显示后台原文。
/// </para>
///
/// <para>
/// 上传的载荷是 App 拼出的规范 JSON v1，只含「可导入」的行：Worker 收到后会按 json-v1 重新解析并核对条数，
/// 所以字段名、时间偏移与精度必须与 GachaParser 的口径逐字对齐。重复与冲突的行不上传——库里已经有的东西
/// 不该再走一遍写入链路（跨批重复由库里的身份唯一索引兜底，提交时以「跳过」上报）。
/// </para>
/// </summary>
public partial class HistoryPage : UserControl
{
    /// <summary>一页多少行（服务上限 500；50 行足够看清，也不会把回包撑大）。</summary>
    private const int PageSize = 50;

    /// <summary>待核对列表最多显示多少条（只是样例，全量在文件里）。</summary>
    private const int MaxReviewLines = 20;

    private MainWindow? _host;
    private MainWindow.HistoryQueryArgs _filter = MainWindow.HistoryQueryArgs.Empty;
    private int _offset;
    private long _total;
    private string? _pendingPayload;
    private int _pendingCount;
    private CancellationTokenSource? _uploadCts;
    private bool _busy;

    public HistoryPage()
    {
        InitializeComponent();
        // 本机没有 Tesseract：入口常驻禁用，原因码照实写出来（ocr-unavailable）。
        OcrButton.IsEnabled = false;
        OcrButton.ToolTip = MainWindow.HistoryReason("ocr-unavailable");
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>主窗口（由主窗口在构造时注入）。</summary>
    public MainWindow? Host { get => _host; set => _host = value; }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        _host.AppStateChanged += RefreshChrome;
        RefreshChrome();
        _ = RefreshAllAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        _host.AppStateChanged -= RefreshChrome;
        // 离开页面就把在途导入喊停：上传循环收到取消后会补一条 HistoryAbort。
        _uploadCts?.Cancel();
    }

    // ===== 按钮可用性 =====

    private void RefreshChrome()
    {
        var connected = _host?.IsStarted == true;
        var idle = !_busy;
        ImportFileButton.IsEnabled = connected && idle;
        PastePreviewButton.IsEnabled = connected && idle;
        ApplyFilterButton.IsEnabled = connected && idle;
        ClearFilterButton.IsEnabled = connected && idle;
        RefreshButton.IsEnabled = connected && idle;
        SaveButton.IsEnabled = connected && idle && _pendingPayload is not null;
        CancelButton.IsEnabled = _busy;
        RevokeButton.IsEnabled = connected && idle && SelectedBatch() is { Revocable: true };
        PrevPageButton.IsEnabled = connected && idle && _offset > 0;
        NextPageButton.IsEnabled = connected && idle && _offset + PageSize < _total;
        // OCR 入口永远禁用：这里不再打开它，免得 RefreshChrome 把禁用态冲掉。
        if (!connected) StatsHint.Text = "服务没在跑，先点「启动服务」";
    }

    // ===== 导入 =====

    private void OnImportFileClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择抽卡记录文件",
            Filter = "抽卡记录 (*.json;*.csv)|*.json;*.csv|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog() != true) return;

        string text;
        try
        {
            text = File.ReadAllText(dialog.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _host?.Append($"读取抽卡记录失败：{ex.Message}");
            SaveHint.Text = "读不到这个文件，检查路径与权限后再试";
            return;
        }

        Preview(text, Path.GetFileName(dialog.FileName));
    }

    private void OnPreviewPasteClicked(object sender, RoutedEventArgs e) => Preview(PasteBox.Text, "粘贴内容");

    private void OnOcrClicked(object sender, RoutedEventArgs e)
        => SaveHint.Text = MainWindow.HistoryReason("ocr-unavailable");

    /// <summary>
    /// 预览：整体解析 → 四类分色（可导入 / 重复 / 冲突 / 待核对）。
    /// 只有「可导入」的行会拼成上传载荷；重复与冲突不上传，待核对的行不下传（Worker 那边同样会整批拒绝）。
    /// </summary>
    private void Preview(string text, string sourceName)
    {
        if (_host is null) return;
        SourceText.Text = $"来源：{sourceName}";

        var accountId = _host.AccountSnapshot?.AccountId ?? AccountPaths.DefaultAccountId;
        var regionId = _host.AccountSnapshot?.RegionId ?? AccountRegistry.DefaultRegionId;
        var parsed = GachaParser.ParseAuto(text, regionId);
        if (parsed.FatalReason is { } fatal)
        {
            ResetPreview();
            PreviewNoteText.Text = $"这份内容整体读不出来：{Describe(fatal)}，没有可导入的行。";
            return;
        }

        var review = new List<string>();
        var accepted = new List<GachaRecord>();
        foreach (var item in parsed.Items)
        {
            if (item.Reason is { } reason)
            {
                // 坏稀有度那类仍带记录（Unknown），把卡池与物品名带出来才定位得到那一行。
                var where = item.Record is { } partial ? $"（{partial.PoolId} / {partial.ItemName}）" : string.Empty;
                review.Add(Describe(reason) + where);
                continue;
            }

            if (item.Record is { } record) accepted.Add(record);
        }

        var merge = GachaDedupe.Merge(accountId, Array.Empty<GachaRecord>(), accepted);
        var fresh = new List<GachaRecord>(merge.NewCount);
        foreach (var entry in merge.Entries)
        {
            if (entry.Kind == GachaMergeKind.New) fresh.Add(entry.Record);
        }

        PreviewOkText.Text = Number(fresh.Count);
        PreviewDuplicateText.Text = Number(merge.DuplicateCount);
        PreviewConflictText.Text = Number(merge.ConflictCount);
        PreviewReviewText.Text = Number(review.Count);
        _pendingPayload = fresh.Count > 0 ? BuildPayload(fresh) : null;
        _pendingCount = fresh.Count;
        PreviewNoteText.Text = DescribePreview(fresh.Count, merge.DuplicateCount, merge.ConflictCount, review.Count);

        ReviewPanel.Visibility = review.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ReviewList.Children.Clear();
        foreach (var line in review.Take(MaxReviewLines))
        {
            ReviewList.Children.Add(new TextBlock
            {
                Text = "· " + line, FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = Paint("WaitBrush"),
            });
        }

        if (review.Count > MaxReviewLines)
        {
            ReviewList.Children.Add(new TextBlock
            {
                Text = $"… 还有 {review.Count - MaxReviewLines} 行同类问题", FontSize = 11, Foreground = Paint("FaintBrush"),
            });
        }

        SaveHint.Text = _pendingPayload is null
            ? "没有可保存的行：先修掉上面列出的问题再导入"
            : "确认无误后点「确认保存」；保存成功后统计会立刻按新数据重算";
        RefreshChrome();
    }

    /// <summary>
    /// 把「可导入」的行拼成规范 JSON v1。时间按原始偏移还原成本地时间，精度沿用原记录
    /// （秒 → 带秒，分钟 → 不带）：Worker 重新解析出来的条数、时间与身份必须与预览一致。
    /// </summary>
    private static string BuildPayload(IReadOnlyList<GachaRecord> records)
    {
        var items = new JsonArray();
        foreach (var record in records)
        {
            var item = new JsonObject
            {
                ["pool"] = record.PoolId,
                ["item"] = record.ItemName,
                ["rarity"] = (int)record.Rarity,
                ["at"] = LocalStamp(record),
            };
            if (record.SourceId is { } sourceId) item["id"] = sourceId;
            items.Add(item);
        }

        return new JsonObject { ["schema"] = "xingyuan.gacha/1", ["items"] = items }.ToJsonString();
    }

    private static string LocalStamp(GachaRecord record)
    {
        var local = record.OccurredAt.ToOffset(TimeSpan.FromMinutes(record.OriginalOffsetMinutes));
        return record.Precision == GachaTimePrecision.Second
            ? local.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture)
            : local.ToString("yyyy-MM-dd'T'HH:mmzzz", CultureInfo.InvariantCulture);
    }

    private async void OnSaveClicked(object sender, RoutedEventArgs e)
    {
        if (_host is null || _pendingPayload is not { } payload || _pendingCount <= 0) return;
        _busy = true;
        _uploadCts = new CancellationTokenSource();
        RefreshChrome();
        SaveHint.Text = "正在上传…";

        try
        {
            var outcome = await _host.UploadHistoryAsync(
                payload,
                "json-v1",
                _pendingCount,
                (done, total) => SaveHint.Text = $"正在上传第 {done} / {total} 块…",
                _uploadCts.Token);
            if (!outcome.Ok)
            {
                SaveHint.Text = $"没保存成功：{MainWindow.HistoryReason(outcome.Reason)}";
                return;
            }

            var line = outcome.Status == "Duplicate"
                ? $"这一批之前已经导入过（批次 {outcome.BatchId}），没有重复写入。"
                : $"已保存 {outcome.Written} 条（跳过 {outcome.Skipped} 条库里已有的记录）。";
            ResetPreview();
            _offset = 0;
            await RefreshAllAsync();
            SaveHint.Text = line;
        }
        finally
        {
            _busy = false;
            _uploadCts?.Dispose();
            _uploadCts = null;
            RefreshChrome();
        }
    }

    private void OnCancelClicked(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            _uploadCts?.Cancel();
            SaveHint.Text = "已请求取消，正在丢弃这次暂存…";
            return;
        }

        ResetPreview();
        PreviewNoteText.Text = "已放弃这次预览";
        SaveHint.Text = "--";
        RefreshChrome();
    }

    private void ResetPreview()
    {
        _pendingPayload = null;
        _pendingCount = 0;
        PreviewOkText.Text = PreviewDuplicateText.Text = PreviewConflictText.Text = PreviewReviewText.Text = "--";
        ReviewList.Children.Clear();
        ReviewPanel.Visibility = Visibility.Collapsed;
    }

    // ===== 筛选与分页 =====

    private async void OnApplyFilterClicked(object sender, RoutedEventArgs e)
    {
        if (!TryBuildFilter(out var filter, out var reason))
        {
            FilterHintText.Text = reason;
            return;
        }

        _filter = filter;
        _offset = 0;
        FilterHintText.Text = "时间格式示例：2026-12-11T08:00:00+08:00";
        await RefreshAllAsync();
    }

    private async void OnClearFilterClicked(object sender, RoutedEventArgs e)
    {
        FilterPoolBox.Text = FilterItemBox.Text = FilterRarityBox.Text = FilterFromBox.Text = FilterToBox.Text = string.Empty;
        _filter = MainWindow.HistoryQueryArgs.Empty;
        _offset = 0;
        FilterHintText.Text = "时间格式示例：2026-12-11T08:00:00+08:00";
        await RefreshAllAsync();
    }

    private async void OnRefreshClicked(object sender, RoutedEventArgs e)
    {
        _offset = 0;
        await RefreshAllAsync();
    }

    private async void OnPrevPageClicked(object sender, RoutedEventArgs e)
    {
        _offset = Math.Max(0, _offset - PageSize);
        await RefreshPageAsync();
    }

    private async void OnNextPageClicked(object sender, RoutedEventArgs e)
    {
        _offset += PageSize;
        await RefreshPageAsync();
    }

    /// <summary>筛选框 → 查询条件。稀有度只认 3/4/5，时间必须带时区（与 Worker 侧口径一致）。</summary>
    private bool TryBuildFilter(out MainWindow.HistoryQueryArgs filter, out string reason)
    {
        filter = MainWindow.HistoryQueryArgs.Empty;
        reason = string.Empty;

        int? rarity = null;
        if (FilterRarityBox.Text.Trim() is { Length: > 0 } rarityText)
        {
            if (!int.TryParse(rarityText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                || value is not (3 or 4 or 5))
            {
                reason = MainWindow.HistoryReason("history-filter-rarity-invalid");
                return false;
            }

            rarity = value;
        }

        if (!TryParseTime(FilterFromBox.Text, out var from) || !TryParseTime(FilterToBox.Text, out var to))
        {
            reason = MainWindow.HistoryReason("history-filter-time-invalid");
            return false;
        }

        if (from is { } lower && to is { } upper && upper < lower)
        {
            reason = MainWindow.HistoryReason("history-filter-range-invalid");
            return false;
        }

        filter = new MainWindow.HistoryQueryArgs(FilterPoolBox.Text, FilterItemBox.Text, rarity, from, to, false);
        return true;
    }

    private static bool TryParseTime(string? text, out DateTimeOffset? at)
    {
        at = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (!DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return false;
        }

        at = parsed;
        return true;
    }

    // ===== 刷新 =====

    private async Task RefreshAllAsync()
    {
        if (_host is null) return;
        ApplySummary(await _host.RequestHistorySummaryAsync(_filter, 20));
        await RefreshPageAsync();
    }

    private async Task RefreshPageAsync()
    {
        if (_host is null) return;
        ApplyPage(await _host.RequestHistoryQueryAsync(_filter, _offset, PageSize));
    }

    private void ApplySummary(MainWindow.HistorySummaryInfo summary)
    {
        if (summary.Error is { } error)
        {
            StatsHint.Text = MainWindow.HistoryReason(error);
            TotalText.Text = PoolsText.Text = RaritiesText.Text = ItemsText.Text = "--";
            CoverageText.Text = IntervalText.Text = GapText.Text = "--";
            BatchList.Items.Clear();
            BatchEmptyText.Visibility = Visibility.Visible;
            RefreshChrome();
            return;
        }

        StatsHint.Text = "分母只含未撤销批次里通过筛选的记录";
        TotalText.Text = $"{Number(summary.Total)} 条";
        PoolsText.Text = BucketLine(summary.Pools, summary.PoolsDropped, key => key);
        RaritiesText.Text = BucketLine(summary.Rarities, summary.RaritiesDropped, RarityLabel);
        ItemsText.Text = BucketLine(summary.Items, summary.ItemsDropped, key => key);
        CoverageText.Text = Coverage(summary.FirstUtc, summary.LastUtc);
        IntervalText.Text = Interval(summary);
        GapText.Text = $"{Number(summary.GapCount)} 处缺口（相邻间隔超过 {summary.GapThresholdSeconds / 60} 分钟算一处；"
            + "从记录里看不出的抽取不会凭空补上）";

        BatchList.Items.Clear();
        foreach (var batch in summary.Batches) BatchList.Items.Add(new ListBoxItem { Content = BatchLine(batch), Tag = batch });
        BatchEmptyText.Visibility = BatchList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BatchHint.Text = summary.Batches.Count == 0
            ? "还没有导入过批次"
            : "选中一批可以撤销；撤销后统计不再计入它，但记录行仍在库里";
        RefreshChrome();
    }

    private void ApplyPage(MainWindow.HistoryPageInfo page)
    {
        if (page.Error is { } error)
        {
            RowsList.Items.Clear();
            RowsEmptyText.Text = MainWindow.HistoryReason(error);
            RowsEmptyText.Visibility = Visibility.Visible;
            RowsPageText.Text = "--";
            _total = 0;
            RefreshChrome();
            return;
        }

        _total = page.Total;
        RowsList.Items.Clear();
        foreach (var row in page.Rows) RowsList.Items.Add(new ListBoxItem { Content = RowLine(row), Tag = row });
        RowsEmptyText.Text = _total == 0 ? "还没有记录，先导入一次" : "这一页没有数据了";
        RowsEmptyText.Visibility = page.Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RowsPageText.Text = _total == 0
            ? "共 0 条"
            : $"第 {_offset + 1}–{Math.Min(_offset + page.Rows.Count, _total)} 条 / 共 {Number(_total)} 条";
        RefreshChrome();
    }

    // ===== 批次撤销 =====

    private void OnBatchSelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshChrome();

    private async void OnRevokeClicked(object sender, RoutedEventArgs e)
    {
        if (_host is null || SelectedBatch() is not { } batch) return;
        var confirm = MessageBox.Show(
            $"撤销批次 {batch.BatchId}（{Number(batch.RecordCount)} 条）？\n记录不会被删除，只是不再计入统计。",
            "撤销导入批次",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.OK) return;

        _busy = true;
        RefreshChrome();
        try
        {
            var error = await _host.RevokeHistoryBatchAsync(batch.BatchId);
            BatchHint.Text = error is null ? $"已撤销 {batch.BatchId}" : $"撤销失败：{MainWindow.HistoryReason(error)}";
            _offset = 0;
            await RefreshAllAsync();
        }
        finally
        {
            _busy = false;
            RefreshChrome();
        }
    }

    private MainWindow.HistoryBatchInfo? SelectedBatch()
        => (BatchList.SelectedItem as ListBoxItem)?.Tag as MainWindow.HistoryBatchInfo;
}
