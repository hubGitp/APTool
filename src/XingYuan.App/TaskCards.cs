using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XingYuan.App;

/// <summary>一张任务卡片：标题、说明、按顺序执行的段。</summary>
/// <param name="Key">卡片 id（界面内部用，不出现在界面上）。</param>
/// <param name="Steps">按顺序执行的任务 id；一条龙就是两段。</param>
/// <param name="Group">筛选分组：daily = 日常试跑，self = 自检。</param>
internal sealed record TaskCardDef(string Key, string Title, string Summary, string[] Steps, string Group);

/// <summary>
/// 任务卡片定义：卡片有哪些、每张卡片跑什么段，都写在这一处。
/// 页面只渲染这里的数据——以后加卡片不用改页面。
/// </summary>
internal static class TaskCards
{
    public const string Daily = "daily";

    public static readonly IReadOnlyList<TaskCardDef> All = new[]
    {
        new TaskCardDef(Daily, "一键日常（试跑）", "按顺序执行自动拾取与剧情跳过",
            new[] { "pickup.rows", "dialog.skip" }, "daily"),
        new TaskCardDef("pickup", "自动拾取", "识别交互条带，按白名单点击并确认",
            new[] { "pickup.rows" }, "daily"),
        new TaskCardDef("dialog", "剧情跳过", "识别跳过、选项与关闭，按优先级点击",
            new[] { "dialog.skip" }, "daily"),
        new TaskCardDef("claim", "登录与日常领取", "进游戏、领奖励、看邮件、逛商城，一天一块只领一次",
            new[] { "daily.claim" }, "daily"),
        new TaskCardDef("smoke", "采集自检", "只检查采集是否出帧，不模拟键鼠",
            new[] { "capture.smoke" }, "self"),
    };

    /// <summary>触发任务（未接入）：开关永远禁用，说明写清"待实时辅助批次接入"。</summary>
    public static readonly IReadOnlyList<string> Triggers = new[] { "剧情自动跳过", "战斗自动接管", "拾取自动跟随" };

    public const string TriggerNote = "待实时辅助批次接入";

    /// <summary>
    /// 按卡片与开关拼出 StartTask 的参数。返回 null = 两个开关都关（界面要提示"至少选择一段"）。
    /// 一键日常按开关决定包含哪些段；单段卡片直接用 taskId。
    /// </summary>
    public static JsonObject? BuildStart(string cardKey, LocalSettings settings)
    {
        var card = All.FirstOrDefault(c => c.Key == cardKey) ?? All[0];
        var steps = card.Steps.ToList();
        if (card.Key == Daily)
        {
            steps.Clear();
            if (settings.Pickup) steps.Add("pickup.rows");
            if (settings.Dialog) steps.Add("dialog.skip");
            if (settings.Claim) steps.Add("daily.claim");
        }

        if (steps.Count == 0) return null;

        var data = new JsonObject { ["onFail"] = settings.StopOnFail ? "stop" : "continue" };
        if (steps.Count == 1)
        {
            data["taskId"] = steps[0];
        }
        else
        {
            data["chain"] = new JsonArray(steps.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());
        }

        return data;
    }
}

/// <summary>
/// 界面侧的本地设置：任务页开关与采集设置四项。文件坏了回默认值，不挡启动。
/// 注意：界面上显示的"生效值"始终以服务回报为准，这里只是"下次想用的值"。
/// </summary>
internal sealed class LocalSettings
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XingYuan", "ui-settings.json");

    // 任务页开关
    public bool Pickup { get; set; } = true;

    public bool Dialog { get; set; } = true;
    /// <summary>
    /// 日常领取段。默认关：锚点还是 synthetic 占位，真机上只会因缺少控件失败；
    /// 真机截图到位后再把它当默认可选项（1-6 计划里的取舍）。
    /// </summary>
    public bool Claim { get; set; }

    public bool StopOnFail { get; set; } = true;

    public bool OpenOverviewAfterRun { get; set; }

    // 采集设置四项（帧率 / 采集方式 / 像素格式 / 帧池）
    public int TargetFps { get; set; } = 30;

    public string CaptureMode { get; set; } = "Auto";

    public string OutputFormat { get; set; } = "Bgr24";

    public int FramePoolSize { get; set; } = 3;

    public bool NavCollapsed { get; set; }

    // 游戏窗口弹层（对齐 ok-ap）：启动游戏的 exe 路径 + 手动指定的游戏窗口（服务启动后自动补发）。
    public string GamePath { get; set; } = string.Empty;

    public long GameWindowHwnd { get; set; }

    public string GameWindowTitle { get; set; } = string.Empty;

    // 地图页偏好（对齐参考软件）：分类/子分类/细项勾选、隐藏已探索、图标档、提示条透明度、侧栏折叠、当前页签。
    // 分类为「被取消勾选」的集合：新出现的分类默认可见，旧设置不会把新类型藏掉。
    public List<int> MapHiddenCategories { get; set; } = new();

    public List<string> MapHiddenSubCategories { get; set; } = new();

    public List<string> MapHiddenItems { get; set; } = new();

    public List<int> MapExpandedCategories { get; set; } = new();

    public List<string> MapExpandedSubs { get; set; } = new();

    public bool MapHideCollected { get; set; }

    public int MapIconSize { get; set; } = 1;

    public double MapTipOpacity { get; set; } = 1;

    public bool MapSideCollapsed { get; set; }

    public bool MapRouteTab { get; set; }

    public static LocalSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new LocalSettings();
            return JsonSerializer.Deserialize<LocalSettings>(File.ReadAllText(FilePath)) ?? new LocalSettings();
        }
        catch
        {
            // 设置文件坏了不该挡住启动：回默认值，当作第一次用。
            return new LocalSettings();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch
        {
            // 写不进去（只读目录/磁盘满）不该让界面崩：下次再存。
        }
    }

    /// <summary>任务页「恢复默认」：只动任务页开关，采集设置不动（那是设置页的事）。</summary>
    public void RestoreTaskDefaults()
    {
        Pickup = true;
        Dialog = true;
        Claim = false;
        StopOnFail = true;
        OpenOverviewAfterRun = false;
    }
}
