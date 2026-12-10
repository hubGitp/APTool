using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using XingYuan.Core.Frames;

namespace XingYuan.Core.Vision;

/// <summary>
/// 一类可交互图标的灰度补丁（32×18 格尺度梯度幅度），与 <see cref="SceneAnchor"/> 同一套表达：
/// 不存图片、不依赖图像解码器，运行时是纯数组运算。
///
/// 和锚点的区别只有一点：锚点自带矩形（它只在页面上那一处出现），模板不带矩形——
/// 它出现在条带的哪一行是运行时扫出来的。
/// </summary>
public sealed class InteractTemplate
{
    public InteractTemplate(string id, byte[] gray)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("template id 不能为空", nameof(id));
        if (gray.Length != SceneAnchorSet.GridWidth * SceneAnchorSet.GridHeight)
        {
            throw new ArgumentException($"template grid must be {SceneAnchorSet.GridWidth}x{SceneAnchorSet.GridHeight}", nameof(gray));
        }

        Id = id;
        Gray = gray;
        (Mean, Std) = Stats(gray);
    }

    public string Id { get; }

    public byte[] Gray { get; }

    public double Mean { get; }

    public double Std { get; }

    private static (double Mean, double Std) Stats(byte[] values)
    {
        var sum = 0.0;
        var sumSq = 0.0;
        foreach (var v in values)
        {
            sum += v;
            sumSq += v * v;
        }

        var mean = sum / values.Length;
        var variance = Math.Max(0, sumSq / values.Length - mean * mean);
        return (mean, Math.Sqrt(variance));
    }
}

/// <summary>
/// 交互模板集 = 白名单。集合里有什么，才允许点什么；<see cref="Blacklist"/> 里的名字即使有模板
/// 也永不点击（商店购买、退出、充值这类点了就有后果的行）。
///
/// <para>
/// 约定：<c>loot.</c> 开头的模板算“掉落物图标”。拾取确认要判断“掉落有没有变多”，
/// 靠命名约定而不是再配一个字段——少一个字段就少一处能配错的地方。
/// </para>
/// </summary>
public sealed class InteractTemplateSet
{
    /// <summary>默认阈值。0.82 比场景锚点的 0.72 严：点错一行的代价比漏点一行大得多。</summary>
    public const double DefaultThreshold = 0.82;

    public const double MinThreshold = 0.3;

    public const double MaxThreshold = 0.99;

    public const string LootPrefix = "loot.";

    public const string DefaultFileName = "interact.json";

    private readonly List<InteractTemplate> _templates = new();
    private readonly HashSet<string> _blacklist = new(StringComparer.Ordinal);

    public double Threshold { get; private set; } = DefaultThreshold;

    /// <summary>模板文件里带的条带；没配时由调用方决定（任务 args → <see cref="InteractionBand.Default"/>）。</summary>
    public InteractionBand? Band { get; private set; }

    /// <summary>模板来源标记，写进日志用：synthetic 的模板只适合自测，不能拿去点真机。</summary>
    public string Source { get; private set; } = "unknown";

    public IReadOnlyList<InteractTemplate> Templates => _templates;

    public IReadOnlyCollection<string> Blacklist => _blacklist;

    public int Count => _templates.Count;

    public InteractTemplateSet Add(InteractTemplate template)
    {
        if (Find(template.Id) is not null) throw new ArgumentException($"模板 id 重复：{template.Id}", nameof(template));
        _templates.Add(template);
        return this;
    }

    public InteractTemplateSet SetThreshold(double value)
    {
        if (value < MinThreshold || value > MaxThreshold)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, $"阈值必须在 {MinThreshold}~{MaxThreshold}");
        }

        Threshold = value;
        return this;
    }

    public InteractTemplateSet SetBand(InteractionBand band)
    {
        Band = band;
        return this;
    }

    public InteractTemplateSet SetSource(string source)
    {
        Source = source;
        return this;
    }

    /// <summary>加入黑名单。不校验模板是否存在——<see cref="Parse"/> 才校验，构造期允许先排后加。</summary>
    public InteractTemplateSet Disallow(params string[] ids)
    {
        foreach (var id in ids)
        {
            if (!string.IsNullOrWhiteSpace(id)) _blacklist.Add(id);
        }

        return this;
    }

    public InteractTemplate? Find(string id)
    {
        foreach (var template in _templates)
        {
            if (string.Equals(template.Id, id, StringComparison.Ordinal)) return template;
        }

        return null;
    }

    public bool IsKnown(string id) => Find(id) is not null;

    public bool IsBlacklisted(string id) => _blacklist.Contains(id);

    public static bool IsLootId(string id) => id.StartsWith(LootPrefix, StringComparison.Ordinal);

    /// <summary>
    /// 扫一遍条带：每行取分数最高的模板，返回“这一行是什么”。低于阈值的行也返回，
    /// 让策略层能给出 low-score 之类的拒绝理由，而不是让调用方自己猜。
    /// </summary>
    public IReadOnlyList<InteractionCandidate> Scan(FrameBuffer frame, InteractionBand band)
    {
        var rows = band.RowCount;
        if (rows <= 0 || _templates.Count == 0 || frame.Meta.Width <= 0 || frame.Meta.Height <= 0)
        {
            return Array.Empty<InteractionCandidate>();
        }

        var result = new List<InteractionCandidate>(rows);
        Span<byte> sample = stackalloc byte[SceneAnchorSet.GridWidth * SceneAnchorSet.GridHeight];
        for (var row = 0; row < rows; row++)
        {
            var rect = band.RowRect(row);
            SceneAnchorSet.SampleInto(frame, rect, sample);
            var best = double.NegativeInfinity;
            InteractTemplate? hit = null;
            foreach (var template in _templates)
            {
                var score = SceneAnchorSet.Similarity(sample, template.Gray, template.Mean, template.Std);
                if (score <= best) continue;
                best = score;
                hit = template;
            }

            if (hit is null) continue;
            result.Add(new InteractionCandidate(hit.Id, row, best, rect));
        }

        return result;
    }

    /// <summary>
    /// 在参考系矩形内按步长滑窗扫描（传送地图这类二维散布的图标用；<see cref="Scan"/> 只支持单列条带）。
    ///
    /// 契约：① 步长必须落在 [窗口短边/2, 窗口短边]，非法抛 <see cref="ScanGridException"/>；
    /// ② 窗口与 region 边缘相交不足 100% 的不采（被视口裁掉一半的图标分数不可信，点了会点偏）；
    /// ③ 每窗取最高分模板，低于 <paramref name="minScore"/> 的窗口不留；**一个都没过时回一条最高分**，
    /// 让策略层能报具名的低分理由，又不至于把 1320 个窗口全倒给上层；
    /// ④ 超耗时上界抛 <see cref="ScanTimeoutException"/>（不变式 4：只在事件驱动时扫，不进 30fps 热路径）。
    /// </summary>
    public IReadOnlyList<RegionCandidate> ScanRegion(
        FrameBuffer frame, RectI region, int stepX, int stepY, double minScore,
        RectI? window = null, int budgetMs = TeleportScanLimits.DefaultBudgetMs, double minScoreGap = 0)
    {
        var size = window ?? new RectI(0, 0, TeleportScanLimits.DefaultWindowWidth, TeleportScanLimits.DefaultWindowHeight);
        if (!TeleportScanLimits.IsValidStep(stepX, stepY, size.Width, size.Height))
        {
            throw new ScanGridException($"step={stepX}x{stepY} window={size.Width}x{size.Height}");
        }

        if (_templates.Count == 0 || frame.Meta.Width <= 0 || frame.Meta.Height <= 0)
        {
            return Array.Empty<RegionCandidate>();
        }

        var hits = new List<RegionCandidate>();
        var best = default(RegionCandidate);
        var bestScore = double.NegativeInfinity;
        var scanned = 0;
        var clock = Stopwatch.StartNew();
        Span<byte> sample = stackalloc byte[SceneAnchorSet.GridWidth * SceneAnchorSet.GridHeight];

        for (var y = region.Y; y + size.Height <= region.Y + region.Height; y += stepY)
        {
            for (var x = region.X; x + size.Width <= region.X + region.Width; x += stepX)
            {
                var win = new RectI(x, y, size.Width, size.Height);
                SceneAnchorSet.SampleInto(frame, win, sample);
                InteractTemplate? hit = null;
                var score = double.NegativeInfinity;
                var runnerUp = double.NegativeInfinity;
                foreach (var template in _templates)
                {
                    var value = SceneAnchorSet.Similarity(sample, template.Gray, template.Mean, template.Std);
                    if (value <= score)
                    {
                        runnerUp = Math.Max(runnerUp, value);
                        continue;
                    }

                    runnerUp = score;
                    score = value;
                    hit = template;
                }

                scanned++;
                if (scanned % TeleportScanLimits.BudgetCheckEvery == 0 && clock.ElapsedMilliseconds > budgetMs)
                    throw new ScanTimeoutException(scanned, clock.ElapsedMilliseconds, budgetMs);

                if (hit is null || score - runnerUp < minScoreGap) continue;
                var candidate = new RegionCandidate(hit.Id, score, win);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }

                if (score >= minScore) hits.Add(candidate);

            }
        }

        if (hits.Count == 0 && bestScore > double.NegativeInfinity) hits.Add(best);
        return hits;
    }

    public string ToJson()
    {
        var templates = new JsonArray();
        foreach (var template in _templates)
        {
            templates.Add(new JsonObject
            {
                ["id"] = template.Id,
                ["gray"] = Convert.ToBase64String(template.Gray),
            });
        }

        var root = new JsonObject
        {
            ["version"] = 1,
            ["grid"] = new JsonArray(SceneAnchorSet.GridWidth, SceneAnchorSet.GridHeight),
            ["threshold"] = Threshold,
            ["source"] = Source,
            ["blacklist"] = new JsonArray(_blacklist.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
            ["templates"] = templates,
        };
        if (Band is { } band) root["band"] = new JsonArray(band.X, band.Y, band.Width, band.Height, band.RowHeight);
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    public static InteractTemplateSet Load(string path) => Parse(File.ReadAllText(path));

    /// <summary>
    /// 解析模板文件。所有坏数据统一抛 <see cref="FormatException"/>：
    /// 调用方只需 catch 一处，就能把“模板文件坏了”变成任务失败理由而不是未处理异常。
    /// </summary>
    public static InteractTemplateSet Parse(string json)
    {
        try
        {
            return ParseCore(json);
        }
        catch (FormatException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new FormatException("interact-templates: " + ex.Message, ex);
        }
    }

    private static InteractTemplateSet ParseCore(string json)
    {
        var root = JsonNode.Parse(json)?.AsObject() ?? throw new FormatException("interact-templates: 空文件");
        var version = root["version"]?.GetValue<int>() ?? 0;
        if (version != 1) throw new FormatException($"interact-templates: 不支持的版本 {version}");

        if (root["grid"] is JsonArray grid
            && (grid[0]!.GetValue<int>() != SceneAnchorSet.GridWidth || grid[1]!.GetValue<int>() != SceneAnchorSet.GridHeight))
        {
            throw new FormatException($"interact-templates: grid 必须是 {SceneAnchorSet.GridWidth}x{SceneAnchorSet.GridHeight}");
        }

        var set = new InteractTemplateSet();
        if (root["threshold"] is JsonNode threshold) set.SetThreshold(threshold.GetValue<double>());
        if (root["source"] is JsonNode source) set.SetSource(source.GetValue<string>());
        if (root["band"] is JsonArray band)
        {
            if (band.Count != 5) throw new FormatException("interact-templates: band 需要 5 个整数");
            set.SetBand(new InteractionBand(
                band[0]!.GetValue<int>(),
                band[1]!.GetValue<int>(),
                band[2]!.GetValue<int>(),
                band[3]!.GetValue<int>(),
                band[4]!.GetValue<int>()));
        }

        var templates = root["templates"]?.AsArray() ?? throw new FormatException("interact-templates: 缺少 templates");
        if (templates.Count == 0) throw new FormatException("interact-templates: templates 为空");
        foreach (var node in templates)
        {
            var id = node?["id"]?.GetValue<string>() ?? throw new FormatException("interact-templates: 模板缺少 id");
            var gray = Convert.FromBase64String(node["gray"]?.GetValue<string>() ?? throw new FormatException($"interact-templates: {id} 缺少 gray"));
            try
            {
                set.Add(new InteractTemplate(id, gray));
            }
            catch (ArgumentException ex)
            {
                throw new FormatException("interact-templates: " + ex.Message, ex);
            }
        }

        if (root["blacklist"] is JsonArray blacklist)
        {
            foreach (var node in blacklist)
            {
                var id = node?.GetValue<string>() ?? throw new FormatException("interact-templates: blacklist 里有非字符串");
                // 黑名单里的名字必须真有模板：名字拼错时静默失效，比直接报错危险得多。
                if (!set.IsKnown(id)) throw new FormatException($"interact-templates: 黑名单里的 {id} 没有对应模板");
                set.Disallow(id);
            }
        }

        return set;
    }
}
/// <summary>
/// 二维区域滑窗的一次命中：命中的模板 id、分数、窗口在参考系里的矩形。
/// 窗口中心同时给出参考系与帧内像素两套坐标，避免调用方各算一份。
/// </summary>
public readonly record struct RegionCandidate(string TemplateId, double Score, RectI Window)
{
    public Vec2 ReferenceCenter => new(Window.X + Window.Width / 2.0, Window.Y + Window.Height / 2.0);

    public Vec2 FrameCenter(FrameMeta meta) => new(
        ReferenceCenter.X * meta.Width / SceneAnchorSet.ReferenceWidth,
        ReferenceCenter.Y * meta.Height / SceneAnchorSet.ReferenceHeight);
}

/// <summary>区域滑窗的步长与预算约束（不变式：步长 ≥ 图标短边一半、≤ 图标短边，否则会重复计数或漏检）。</summary>
public static class TeleportScanLimits
{
    /// <summary>滑窗参考尺寸（1920×1080 口径）。传送点图标在参考系里约 44~48 px。</summary>
    public const int DefaultWindowWidth = 48;

    public const int DefaultWindowHeight = 44;

    /// <summary>单次全屏扫描的耗时上界（毫秒）。超界报 <c>scan-timeout</c>，绝不硬等。</summary>
    public const int DefaultBudgetMs = 400;

    /// <summary>预算检查的窗口间隔：每 64 窗看一次表，避免每窗读时钟把预算本身吃掉。</summary>
    public const int BudgetCheckEvery = 64;

    public const string ScanGridInvalid = "scan-grid-invalid";

    public const string ScanTimeout = "scan-timeout";

    /// <summary>步长合法区间 = [窗口短边/2, 窗口短边]。非法直接抛，不进扫描循环。</summary>
    public static bool IsValidStep(int stepX, int stepY, int windowWidth, int windowHeight)
    {
        var shortSide = Math.Min(windowWidth, windowHeight);
        var minStep = Math.Max(2, (shortSide + 1) / 2);
        return stepX >= minStep && stepX <= shortSide && stepY >= minStep && stepY <= shortSide;
    }
}

/// <summary>扫描步长越界。<see cref="Reason"/> 就是台账里的失败原因字面量。</summary>
public sealed class ScanGridException(string detail)
    : Exception($"{TeleportScanLimits.ScanGridInvalid}:{detail}")
{
    public string Reason => TeleportScanLimits.ScanGridInvalid;

    public string Detail { get; } = detail;
}

/// <summary>单次扫描超耗时上界。<see cref="Reason"/> 就是台账里的失败原因字面量。</summary>
public sealed class ScanTimeoutException(int windows, long elapsedMs, int budgetMs)
    : Exception($"{TeleportScanLimits.ScanTimeout}:{elapsedMs}ms/{budgetMs}ms ({windows} 窗)")
{
    public string Reason => TeleportScanLimits.ScanTimeout;

    public int Windows { get; } = windows;

    public long ElapsedMs { get; } = elapsedMs;

    public int BudgetMs { get; } = budgetMs;
}
