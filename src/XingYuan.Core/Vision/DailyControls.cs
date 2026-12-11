using XingYuan.Core.Frames;
using XingYuan.Core.Tasks;

namespace XingYuan.Core.Vision;

/// <summary>日常数据不可用的具名理由。模块直接把它当失败理由用，不另包装。</summary>
public sealed class DailyDataException : Exception
{
    public DailyDataException(string reason)
        : base(reason) => Reason = reason;

    public string Reason { get; }
}

/// <summary>一个控件的探测结论。<see cref="Hit"/> 为 false 时一律不许点（fail-closed）。</summary>
public readonly record struct DailyControl(string Name, double Score, bool Hit, Vec2 Click);

/// <summary>一帧的探测结论：只含本模块用到的控件分数。</summary>
public sealed record DailyProbe(IReadOnlyList<DailyControl> Controls)
{
    public DailyControl? Control(string name)
    {
        foreach (var control in Controls)
        {
            if (string.Equals(control.Name, name, StringComparison.Ordinal)) return control;
        }

        return null;
    }

    public bool Hit(string name) => Control(name) is { Hit: true };
}

/// <summary>
/// 日常页控件：把 <c>anchors.json</c> 里的 <c>daily.*</c> 锚点解释成「今天能不能点、点哪里」。
///
/// <para>
/// 为什么复用锚点文件而不新建数据文件：<c>anchors.json</c> 已有唯一的生成工具
/// （<c>tools/build_anchors.py</c>）和加载器（<see cref="SceneAnchorSet.Load"/>），
/// 再开一套只会让「换真机截图」变成两处手工活。真机帧到位后只换数据，这个类不用改。
/// </para>
///
/// <para>
/// 命名口径：<c>daily.hud</c> 是「已进游戏」的唯一证据；<c>daily.&lt;分区&gt;.open</c> 是 HUD 上的入口，
/// <c>page</c>/<c>claim</c>/<c>empty</c> 是页面上的三种状态；<c>daily.close</c> 关闭页面；
/// <c>daily.popup.close</c> 是盖在页面上的公告/奖励弹窗的关闭钮。登录页的「进入游戏」直接复用
/// 1-1 就有的 <c>enter_button</c>，不重复定义同一个按钮。
/// </para>
/// </summary>
public sealed class DailyControls
{
    public const string HudAnchor = "daily.hud";
    public const string PopupClose = "daily.popup.close";
    public const string CloseControl = "daily.close";

    /// <summary>登录页的「进入游戏」按钮（1-1 的 Login 场景已有）。</summary>
    public const string LoginEnter = "enter_button";

    public static string OpenOf(string section) => $"daily.{section}.open";

    public static string PageOf(string section) => $"daily.{section}.page";

    public static string ClaimOf(string section) => $"daily.{section}.claim";

    public static string EmptyOf(string section) => $"daily.{section}.empty";

    private readonly SceneAnchorSet _set;
    private readonly Dictionary<string, SceneAnchor> _anchors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _thresholds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SceneId> _scenes = new(StringComparer.Ordinal);
    private readonly List<string> _names = [];
    private readonly HashSet<string> _sources = new(StringComparer.Ordinal);

    private DailyControls(SceneAnchorSet set) => _set = set;

    /// <summary>本模块必须用到的锚点名（按 <paramref name="sections"/> 推导）。</summary>
    public static IReadOnlyList<string> Required(IReadOnlyList<string> sections)
    {
        var names = new List<string> { HudAnchor, PopupClose };
        foreach (var section in sections)
        {
            if (string.Equals(section, DailySections.Login, StringComparison.Ordinal))
            {
                names.Add(LoginEnter);
                continue;
            }

            names.Add(OpenOf(section));
            names.Add(PageOf(section));
            names.Add(ClaimOf(section));
            names.Add(EmptyOf(section));
            names.Add(CloseControl);
        }

        return names;
    }

    public static DailyControls Load(string path, IReadOnlyList<string> sections)
    {
        SceneAnchorSet set;
        try
        {
            set = SceneAnchorSet.Load(path);
        }
        catch (Exception ex) when (ex is NullReferenceException or InvalidOperationException or KeyNotFoundException)
        {
            // 结构对不上（缺 scenes/anchors、id 或 threshold 类型错）在 JSON 解析层是 NRE/InvalidOperation，
            // 直接漏出去就是整步裸崩溃。改判 ArgumentException，让模块照常报 anchors-invalid。
            throw new ArgumentException($"anchors: {ex.Message}", ex);
        }

        return From(set, sections);
    }

    /// <summary>从锚点集派生。缺控件一律抛 <see cref="DailyDataException"/>，绝不带着半套锚点开工。</summary>
    public static DailyControls From(SceneAnchorSet set, IReadOnlyList<string> sections)
    {
        var controls = new DailyControls(set);

        // 跨场景按名字建索引：控件属于哪个场景是分类器的事，取点只看名字。
        foreach (var (scene, list) in set.All)
        {
            foreach (var anchor in list)
            {
                if (!anchor.Name.StartsWith("daily.", StringComparison.Ordinal)
                    && !string.Equals(anchor.Name, LoginEnter, StringComparison.Ordinal))
                {
                    continue;
                }

                controls._anchors[anchor.Name] = anchor;
                controls._thresholds[anchor.Name] = set.ThresholdFor(scene, anchor);
                controls._scenes[anchor.Name] = scene;
            }
        }

        foreach (var name in Required(sections))
        {
            if (!controls._anchors.ContainsKey(name)) throw new DailyDataException($"daily-controls-missing:{name}");
            // 同一锚点会被多个分区共享（如 daily.close）：只登记一次，省掉重复探同一块像素。
            if (!controls._names.Contains(name)) controls._names.Add(name);
        }

        foreach (var name in controls._names)
        {
            var source = set.SourceOf(controls._scenes[name]) ?? "unknown";
            controls._sources.Add(source);
        }

        return controls;
    }

    /// <summary>控件所在的场景来源标记（real / synthetic-v1 …）。只要有一个不是真机帧，模块会提示。</summary>
    public IReadOnlyCollection<string> Sources => _sources;

    public bool AllReal => _sources.Count == 1 && _sources.Contains("real");

    public int ControlCount => _names.Count;

    public DailyProbe Probe(FrameBuffer frame)
    {
        var list = new List<DailyControl>(_names.Count);
        foreach (var name in _names)
        {
            var anchor = _anchors[name];
            var score = _set.Score(frame, anchor);
            list.Add(new DailyControl(name, score, score >= _thresholds[name], DialogControls.ClickPoint(anchor, frame.Meta)));
        }

        return new DailyProbe(list);
    }
}
