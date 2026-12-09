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
