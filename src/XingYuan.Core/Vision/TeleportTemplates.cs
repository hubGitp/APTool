using XingYuan.Core.Frames;

namespace XingYuan.Core.Vision;

/// <summary>扫描到的一个传送点候选：命中的模板 id、分数、参考系窗口与中心。</summary>
public readonly record struct TeleportCandidate(string TemplateId, double Score, RectI Window)
{
    public Vec2 ReferenceCenter => new(Window.X + Window.Width / 2.0, Window.Y + Window.Height / 2.0);

    public Vec2 FrameCenter(FrameMeta meta) => new(
        ReferenceCenter.X * meta.Width / SceneAnchorSet.ReferenceWidth,
        ReferenceCenter.Y * meta.Height / SceneAnchorSet.ReferenceHeight);
}

/// <summary>
/// <c>teleport.json</c> 的加载、校验与候选去重。格式复用 <see cref="InteractTemplateSet"/>（同一套白名单语义）：
/// <c>tp.*</c> 可点、<c>tp.*_locked</c> 只参与配准永不可点、<c>guard.*</c> 进黑名单永不点。
/// </summary>
public sealed class TeleportTemplateSet
{
    public const string DefaultFileName = "teleport.json";

    /// <summary>可点前缀：白名单靠命名约定表达，不额外加字段（少一个字段就少一处能配错的地方）。</summary>
    public const string ClickablePrefix = "tp.";

    /// <summary>未解锁图标的后缀：这类图标位置可信、但点了没反应，所以只参与配准。</summary>
    public const string LockedSuffix = "_locked";

    /// <summary>合成模板来源标记：只适合自测，真机必须告警。</summary>
    public const string SyntheticSource = "synthetic-v1";

    /// <summary>去重阈值：两个窗口 IoU 超过它就算同一个图标被扫了多次。</summary>
    public const double DedupIou = 0.30;
    private const double IdentityScoreGap = 0.04;

    private readonly InteractTemplateSet _inner;

    private TeleportTemplateSet(InteractTemplateSet inner) => _inner = inner;

    public IReadOnlyList<InteractTemplate> Templates => _inner.Templates;

    public IReadOnlyCollection<string> Blacklist => _inner.Blacklist;

    public double Threshold => _inner.Threshold;

    public string Source => _inner.Source;

    public bool Synthetic => string.Equals(Source, SyntheticSource, StringComparison.Ordinal);

    public int Count => _inner.Count;

    public static bool TryLoad(string path, out TeleportTemplateSet? set, out string reason)
    {
        set = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            reason = TeleportReasonsOf.TemplatesMissing;
            return false;
        }

        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (IOException)
        {
            reason = TeleportReasonsOf.TemplatesUnreadable;
            return false;
        }

        return TryParse(text, out set, out reason);
    }

    public static bool TryParse(string text, out TeleportTemplateSet? set, out string reason)
    {
        set = null;
        // 语法与语义必须分开报：文件坏了（unreadable）要人重铺数据，配置写错（invalid）要人改模板。
        // InteractTemplateSet.Parse 把 JsonException 一并包成了 FormatException（那是交互模板自己的口径），
        // 所以这里先单独做一次语法判定，别让 -unreadable 变成永远走不到的死分支。
        try
        {
            System.Text.Json.Nodes.JsonNode.Parse(text);
        }
        catch (System.Text.Json.JsonException)
        {
            reason = TeleportReasonsOf.TemplatesUnreadable;
            return false;
        }

        InteractTemplateSet? inner;
        try
        {
            inner = InteractTemplateSet.Parse(text);
        }
        catch (System.Text.Json.JsonException)
        {
            reason = TeleportReasonsOf.TemplatesUnreadable;
            return false;
        }
        catch (FormatException)
        {
            // 语义错误（空白名单、黑名单指向不存在的模板、阈值越界）与语法错误必须分开报：
            // 前者是配置写错，后者是文件坏了，处理方式完全不同。
            reason = TeleportReasonsOf.TemplatesInvalid;
            return false;
        }

        if (inner is null || inner.Count == 0)
        {
            reason = TeleportReasonsOf.TemplatesInvalid;
            return false;
        }

        var clickable = 0;
        foreach (var template in inner.Templates)
        {
            if (template.Id.StartsWith(ClickablePrefix, StringComparison.Ordinal)) clickable++;
        }

        if (clickable == 0)
        {
            reason = TeleportReasonsOf.TemplatesInvalid;
            return false;
        }

        set = new TeleportTemplateSet(inner);
        reason = string.Empty;
        return true;
    }

    public bool IsClickable(string templateId) =>
        templateId.StartsWith(ClickablePrefix, StringComparison.Ordinal)
        && !templateId.EndsWith(LockedSuffix, StringComparison.Ordinal)
        && !_inner.Blacklist.Contains(templateId);

    /// <summary>
    /// 扫描 + 去重。<paramref name="rawCount"/> 是去重前的原始命中数（断言与日志都要看得到“扫了多少”）。
    /// </summary>
    public IReadOnlyList<TeleportCandidate> Scan(
        FrameBuffer frame, RectI region, int stepX, int stepY, double minScore, int budgetMs, out int rawCount)
    {
        var raw = _inner.ScanRegion(frame, region, stepX, stepY, minScore, budgetMs: budgetMs, minScoreGap: IdentityScoreGap);
        rawCount = raw.Count;
        var candidates = new List<TeleportCandidate>(raw.Count);
        foreach (var hit in raw)
        {
            if (hit.Score < minScore || _inner.Blacklist.Contains(hit.TemplateId)) continue;
            var candidate = new TeleportCandidate(hit.TemplateId, hit.Score, hit.Window);

            var merged = false;
            for (var i = 0; i < candidates.Count; i++)
            {
                var previous = candidates[i];
                if (Iou(previous.Window, candidate.Window) < DedupIou) continue;
                if (previous.TemplateId != candidate.TemplateId && Math.Abs(previous.Score - candidate.Score) < IdentityScoreGap)
                    continue;
                merged = true;
                if (candidate.Score > candidates[i].Score) candidates[i] = candidate;
                break;
            }

            if (!merged) candidates.Add(candidate);
        }

        candidates.Sort(static (a, b) => b.Score.CompareTo(a.Score));
        return candidates;
    }

    /// <summary>窗口重叠度（IoU）——用于合并重复检测，分数接近的不同身份保留给调用方拒绝。</summary>
    public static double Iou(RectI a, RectI b)
    {
        var x1 = Math.Max(a.X, b.X);
        var y1 = Math.Max(a.Y, b.Y);
        var x2 = Math.Min(a.X + a.Width, b.X + b.Width);
        var y2 = Math.Min(a.Y + a.Height, b.Y + b.Height);
        var w = x2 - x1;
        var h = y2 - y1;
        if (w <= 0 || h <= 0) return 0;
        var intersection = (double)w * h;
        var union = (double)a.Width * a.Height + (double)b.Width * b.Height - intersection;
        return union <= 0 ? 0 : intersection / union;
    }
}

/// <summary>
/// 模板集自己的失败原因字面量。放在 Vision 里是为了不反向依赖 Tasks；
/// <c>TeleportReasons</c> 直接从这三个常量取，保证只有一处定义。
/// </summary>
public static class TeleportReasonsOf
{
    public const string TemplatesMissing = "teleport-templates-missing";
    public const string TemplatesUnreadable = "teleport-templates-unreadable";
    public const string TemplatesInvalid = "teleport-templates-invalid";
}
