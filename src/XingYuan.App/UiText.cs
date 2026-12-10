namespace XingYuan.App;

/// <summary>
/// 文案映射表：界面上所有"把后台的机器说法翻译成人话"都在这里，页面里不写中文长句。
/// 按钮词表固定用词，同一个动作全界面只用一个词（方案 8.2）。
/// </summary>
internal static class UiText
{
    // ===== 按钮词表（固定用词，不混用） =====
    public const string StartService = "启动服务";
    public const string RestartService = "重启服务";
    public const string Stop = "停止";
    public const string Pause = "暂停";
    public const string Resume = "继续";
    public const string StartTask = "开始执行";
    public const string ResumeLast = "继续上次";
    public const string Smoke = "冒烟";
    public const string ExportDiagnostics = "导出诊断包";
    public const string OpenDataFolder = "打开数据目录";
    public const string CaptureSelfCheck = "采集自检";
    public const string RestoreFullScreen = "恢复全屏";
    public const string RestoreDefaults = "恢复默认";
    public const string ClearLog = "清空日志";
    public const string CopyLog = "复制日志";
    public const string CollapseNav = "收起导航";
    public const string ExpandNav = "展开导航";
    public const string ShowAll = "看全部";
    public const string Retry = "重试";
    public const string Stopping = "正在停止…";
    public const string Packaging = "打包中…";

    // ===== 状态词 =====
    public static string WorkerState(string? raw) => raw switch
    {
        "running" => "运行中",
        "idle" => "空闲",
        "starting" => "启动中",
        "stopping" => "停止中",
        "paused" => "已暂停",
        "replaying" => "回放中",
        null or "" => "已连接",
        _ => raw,
    };

    public static string Scene(string? raw) => raw switch
    {
        "World" => "场景 世界",
        "Combat" => "场景 战斗",
        "Dialog" => "场景 对话",
        "MainMenu" => "场景 主菜单",
        "Map" => "场景 地图",
        "Home" => "场景 家园",
        "Login" => "场景 登录",
        "Loading" => "场景 加载中",
        // Unknown 是"认不出来"的正常状态，不是故障：显示 -- 而不是报错。
        _ => "场景 --",
    };

    public static string CaptureMode(string? raw) => raw switch
    {
        null or "" => "--",
        "Wgc" or "wgc" or "WGC" => "窗口采集",
        "BitBlt" or "bitblt" => "屏幕采集",
        "Auto" or "auto" => "自动",
        _ => raw,
    };

    public static string RunStatus(string? raw) => raw switch
    {
        "Succeeded" => "已完成",
        "Failed" => "失败",
        "Canceled" => "已取消",
        "Running" => "进行中",
        _ => "--",
    };

    public static string TaskName(string? taskId) => taskId switch
    {
        "capture.smoke" => "采集自检",
        "pickup.rows" => "自动拾取",
        "dialog.skip" => "剧情跳过",
        "teleport.go" => "传送到点",
        "capture.longrun" => "长跑取样",
        "replay" => "回放",
        "demo.actions" => "自测动作",
        null or "" => "--",
        _ => taskId,
    };

    public static string OutputFormat(string? raw) => raw switch
    {
        "Bgr24" => "二十四位",
        "Bgra32" => "三十二位",
        null or "" => "--",
        _ => raw,
    };

    public static string StoreKind(string? raw) => raw switch
    {
        "sqlite" => "本地数据库",
        "jsonl" => "临时文件",
        null or "" => "未知",
        _ => raw,
    };

    /// <summary>失败原因中文映射（方案 8.3）。界面上不出现后台原文，兜底才显示原文。</summary>
    public static string FailReason(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        // 台账里的原因会带一层 "<taskId>: " 前缀（如 teleport.job: map-not-open）。先剥掉再匹配，
        // 否则每条前缀都落在前缀之外，界面上就只能显示英文原文。
        var text = StripTaskPrefix(raw.Trim());

        if (Starts(text, "templates-missing") || Starts(text, "templates-unreadable") || Starts(text, "templates-invalid"))
            return "缺少或读不到交互模板，需要先补真机模板";
        if (Starts(text, "anchors-missing") || Starts(text, "anchors-unreadable") || Starts(text, "anchors-invalid"))
            return "缺少或读不到剧情锚点";
        if (Starts(text, "dialog-controls-missing")) return "缺少剧情控件锚点";
        if (Starts(text, "no-frame") || Starts(text, "no-usable-frame")) return "读取画面失败，请检查游戏窗口与采集";
        if (Starts(text, "busy")) return "已有任务在运行，请先停止";
        if (Starts(text, "window-not-found")) return "没找到游戏窗口，请先打开游戏";
        if (Starts(text, "config-invalid") || Starts(text, "config-apply-failed")) return "配置不合法或应用失败，请改回合法值";
        if (Starts(text, "input-backend") || Starts(text, "input-blocked")) return "输入后端异常，请重启服务";
        if (Starts(text, "resume-unavailable:not-resumable") || Starts(text, "resume-unsupported"))
            return "这次运行不支持从中间续跑，请重跑";
        if (Starts(text, "resume-unavailable:chain")) return "组合运行不支持从中间续跑，请重跑";
        if (Starts(text, "resume-unavailable:no-checkpoints")) return "没有可续的检查点，请重跑";
        if (Starts(text, "resume-unavailable:already-succeeded")) return "这次运行已经跑完，不用续";
        if (Starts(text, "resume-unavailable")) return "上次运行读不到了，请重跑";
        if (Starts(text, "unknown-task")) return "任务未注册";
        if (Starts(text, "capture-not-running")) return "采集没有在运行";
        if (Starts(text, "replay-active")) return "回放进行中，不能改配置";
        if (Starts(text, "capture failed") || Starts(text, "capture-failed")) return "采集启动失败";
        if (Starts(text, "band-invalid")) return "交互条带参数不合法";
        if (Starts(text, "choice-invalid")) return "选项参数不合法";
        if (Starts(text, "task-build-failed")) return "任务建图失败";
        if (Starts(text, "selftest-fail")) return "自测失败点（仅自测任务会出现）";
        // 1-7 传送全流程（teleport.go）：每一条都要能对上“用户下一步该做什么”，不显示内部代号。
        if (Starts(text, "teleport-anchors-missing")) return "缺少传送锚点，需要补真机锚点";
        if (Starts(text, "teleport-templates-missing") || Starts(text, "teleport-templates-unreadable")
            || Starts(text, "teleport-templates-invalid")) return "缺少或读不到传送模板";
        if (Starts(text, "map-package-missing")) return "找不到地图数据，请先导入地图包";
        if (Starts(text, "map-package-drift")) return "地图包与源数据不是同一版，请重新导入";
        if (Starts(text, "map-not-open")) return "游戏地图没打开";
        if (Starts(text, "map-view-unexpected")) return "当前画面不是地图";
        if (Starts(text, "node-not-found")) return "这张图上找不到该传送点";
        if (Starts(text, "node-ambiguous")) return "这个名称对应多个传送点，请改用传送点 id";
        if (Starts(text, "node-invalid")) return "传送点参数不合法";
        if (Starts(text, "target-not-in-view")) return "地图里没看到这个传送点，请先拖到它附近";
        if (Starts(text, "confirm-panel-missing")) return "没找到传送确认面板";
        if (Starts(text, "confirm-no-effect")) return "点了确认但画面没变，传送没生效";
        if (Starts(text, "arrival-mismatch")) return "到达位置与目标差得太多";
        if (Starts(text, "arrival-unverified")) return "已返回世界，落点未经核验";
        if (Starts(text, "arrival-unconfirmed")) return "到了但没能确认坐标";
        if (Starts(text, "scan-grid-invalid") || Starts(text, "scan-timeout")) return "扫描地图超时或网格不合法";
        if (Starts(text, "interrupted")) return "游戏窗口被中断（最小化或失焦）";

        return text;
    }

    private static bool Starts(string text, string prefix) => text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>剥掉台账原因的 <c>&lt;taskId&gt;: </c> 前缀（形如 <c>teleport.job: map-not-open</c>）。</summary>
    private static string StripTaskPrefix(string text)
    {
        var sep = text.IndexOf(": ", StringComparison.Ordinal);
        if (sep <= 0) return text;
        // 左侧必须长得像任务 id（字母数字与 . _ -）；否则 "capture failed: xxx" 这类整句会被误切。
        for (var i = 0; i < sep; i++)
        {
            if (!char.IsLetterOrDigit(text[i]) && text[i] != '.' && text[i] != '_' && text[i] != '-') return text;
        }

        return text[(sep + 2)..];
    }
}
