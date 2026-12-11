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
        "daily.claim" => "登录与日常领取",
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
        // 1-6 日常领取：每条都在说「停在哪、为什么停」，不出现后台原文。
        if (Starts(text, "daily-controls-missing")) return "缺少日常控件锚点，需要先补真机截图";
        if (Starts(text, "daily-entry-missing")) return "在世界页找不到日常入口";
        if (Starts(text, "page-unreachable")) return "日常页面没打开";
        if (Starts(text, "claim-missing")) return "日常页面里没找到领取按钮";
        if (Starts(text, "claim-unconfirmed")) return "领取没等到确认，按未领到处理";
        if (Starts(text, "popup-stuck")) return "弹窗关不掉，已停下以免点错";
        if (Starts(text, "daily-ledger")) return "日常台账读写失败，为避免重复领取已停下";
        if (Starts(text, "section-invalid")) return "日常分区名写错（应为 登录/领奖/邮件/商城）";
        if (Starts(text, "scene-unexpected")) return "当前不在预期画面，已停下";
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

    // ===== 设计图-第一期：外壳与导航 =====
    public const string AppTagline = "蓝色星原：旅谣";
    public const string PreviewBadge = "内部预览版";
    public const string NavGroupRun = "运行";
    public const string NavGroupGame = "游戏";
    public const string NavGroupTool = "工具";
    public const string NavBadgeTodo = "待接入";
    public const string NavSubOverview = "今日状态一览";
    public const string NavSubTask = "四张任务卡";
    public const string NavSubMap = "点位与传送";
    public const string NavSubAssist = "屏幕指引 · 未接通";
    public const string NavSubHome = "委托自动化 · 未接通";
    public const string NavSubSettings = "采集与台账";
    public const string UserName = "涂山小玉";
    /// <summary>状态栏快捷键串：与 MainWindow.Shell.cs 实际注册的键一一对应，改一处同步另一处。</summary>
    public const string ShortcutEmergencyStop = "紧急停止 F10";
    public const string ShortcutClearLog = "清空日志 Ctrl+L";
    public const string ShortcutExportDiagnostics = "导出诊断包 Ctrl+E";
    public const string ShortcutBackToOverview = "回总览 Ctrl+G";
    public static string StatusShortcuts { get; } =
        "快捷键：" + ShortcutEmergencyStop + " · " + ShortcutClearLog + " · " + ShortcutExportDiagnostics + " · " + ShortcutBackToOverview;
    public const string LabelDropFrames = "丢帧";
    public const string ServiceKeyBadge = "F10";
    public const string BackToTasks = "回到任务页";
    public const string PlaceholderPlanned = "计划中的能力";

    /// <summary>导航底部用户卡的一行状态（"今日委托 · 空闲"）。</summary>
    public static string UserTaskLine(string state) => $"今日委托 · {state}";

    // ===== 设计图-第一期：总览页 =====
    public const string HeroEyebrow = "星原旅途 · 今日委托";
    public const string HeroTitle = "把日常交给星原助手";
    public const string HeroLead = "四张任务卡按顺序跑，随时能停下看清每一步。";
    public const string MetricHintWorker = "空闲 · 可开始任务";
    public const string MetricHintFps = "最近一次心跳";
    public const string MetricHintDrop = "本次启动以来";
    public const string MetricHintMode = "自动选择 · 未降级";
    public const string ResumableEmpty = "还没有可续的运行记录";
    public const string ResumableNote = "不支持续跑的任务不会出现在这里；点卡片本身不会执行任务。";

    // ===== 批次 B：地图与传送 =====
    public const string MapSearchHint = "搜索点位名称";
    public const string MapPackageLabel = "地图包";
    public const string MapNoPackage = "还没有导入地图包，请先在数据目录跑一次地图导入";
    public const string MapNoPoints = "这张图上没有点位";
    public const string MapDetailTitle = "点位详情";
    public const string MapGoHere = "到这里";
    public const string MapPhaseTitle = "执行阶段";
    public const string MapPhaseIdle = "等待开始";
    public const string MapNoSelection = "在左边选一个点位";
    public const string MapReload = "重新读取";
    public const string MapTypeTeleport = "传送点";
    public const string MapTypePoint = "普通点位";
    public const string MapPackageOk = "地图包已校验";
    public const string MapNote = "点位来自本机地图包，和后台读的是同一份。";
    public static string MapPointCount(int count) => $"共 {count} 个点";

    // ===== 批次 B：地图页（页面引导语与执行阶段用词） =====
    public const string MapPageLead = "左边挑点位，中间看详情，右边看阶段。";
    public const string MapPhaseRecognize = "识别地图";
    public const string MapPhaseMove = "移动到点";
    public const string MapPhaseArrive = "到达确认";
    public const string MapPhaseRunning = "进行中";
    public const string MapPhaseDone = "已完成";
    public const string MapPhaseFailed = "失败";
    public const string MapPhaseHint = "点「到这里」开始；阶段只按服务上报显示，没上报就保持等待开始。";
    public const string MapReadFailed = "地图包读不出来，请重新导入";
    public const string MapNoMatch = "没有匹配的点位";
    public const string MapNoTeleportAnchor = "这个点位上没有传送锚点，不能传送";
    public const string MapPointTeleportable = "这个点位上有一个传送锚点，可以直接传过去。";
    public const string MapPointNotTeleportable = "这个点位上没有传送锚点，只能看图定位。";
    public const string MapStartRejected = "服务没有接受这次传送";
    public const string MapRunCanceled = "这次传送已被取消";
    public const string MapFailUnreadable = "这次传送失败了，服务没有给出可读原因";

    // ===== P1-02：结果未知也照实说 =====

    /// <summary>回包没回来（超时 / 断连）：不知道这次跑没跑，绝不猜成功也绝不猜失败。</summary>
    public const string MapResultUnknown =
        "结果未知：服务没有回话（超时或连接中断），不确定这次传送有没有跑起来；可重新点「到这里」再查一次";

    /// <summary>回包拿到了 runId，但这条运行的结论既不在最近结果、也不在台账里。</summary>
    public const string MapResultLost =
        "结果未知：这次运行的结论已经不在服务的最近结果里（可能被后续任务顶掉或台账还没落盘）；可重新点「到这里」再查一次";

    // ===== 批次 C1：地图浏览与瓦片底图 =====
    public const string MapCanvasTitle = "底图";
    public const string MapFit = "回到全图";
    public const string MapZoomInTip = "放大";
    public const string MapZoomOutTip = "缩小";
    public const string MapCanvasHint = "滚轮缩放，按住拖动平移，点一下点位看详情";
    public const string MapAllCategories = "全部类型";
    public const string MapCategoryLabel = "按类型看";
    public const string MapNoBasemap = "这张图还没有底图，只能看点位";
    public const string MapTileMissing = "底图瓦片缺失，先跑一次地图导入";
    public const string MapZoomReadout = "缩放";
    public const string MapDetailCategory = "类型";
    public const string MapDetailNote = "说明";
    public const string MapDetailNoNote = "没有更多说明";
    public static string MapCategoryEntry(string name, int count) => $"{name} · {count}";

    // ===== C2 追踪 =====

    public const string MapTrackTitle = "追踪";
    public const string MapTrackFollow = "追踪这个点";
    public const string MapTrackCancel = "取消追踪";
    public const string MapTrackRouteStart = "按当前筛选顺序追踪";
    public const string MapTrackRouteStop = "停止路线追踪";
    public const string MapTrackNoRoute = "当前列表没有点位，先筛选出要走的点";
    public const string MapTrackRouteDone = "全程走完";
    public const string MapTrackArrived = "到达目标点";
    public const string MapTrackNoPosition = "定位未就绪：还没有拿到当前位置";
    public static string MapTrackDistance(int meters) => $"离目标还有 {meters} 米";
    public static string MapTrackRouteLine(int index, int total, int meters) => $"第 {index} / {total} 站 · 还有 {meters} 米";
    public static string MapTrackTarget(string name) => $"正在追踪 {name}";
    public static string MapPositionWhy(string? code) => code switch
    {
        null or "" => "定位未就绪：还没有拿到当前位置",
        "no-frame" or "no-usable-frame" => "定位未就绪：读不到游戏画面",
        "not-calibrated" or "calibration-missing" => "定位未就绪：缺少小地图标定",
        "no-minimap" or "minimap-hidden" => "定位未就绪：小地图没打开",
        "match-low" or "low-confidence" => "定位未就绪：画面与底图对不上",
        "stale" or "timeout" => "定位未就绪：位置太旧，稍等一下",
        "map-unknown" => "定位未就绪：认不出是哪张图",
        _ => "定位未就绪：稍等或重开地图",
    };

    // ===== 批次 E：竖向分层 =====

    public const string MapHeightUnknown = "高度未知（这个点位没有高度数据）";
    public const string MapStackBadgeUp = "↑";
    public const string MapStackBadgeDown = "↓";

    public static string MapHeightValue(double meters) => $"高度 {meters:0.#} 米";

    /// <summary>详情里的同址提示：几个点位、离最近那一层差多少。</summary>
    public static string MapStackOther(int count, string relation) => $"附近有 {count} 个叠层点位，{relation}";

    public static string MapStackAbove(double meters) => $"在其上方 {meters:0.#} 米";

    public static string MapStackBelow(double meters) => $"在其下方 {meters:0.#} 米";

    public static string MapRowHeight(double meters) => $"高 {meters:0.#} 米";

    /// <summary>
    /// 追踪挨得很近却看不见目标时的提示。只能说「目标这一处还叠着一层、在它上方多少米」，
    /// 甲阶段拿不到玩家高度，所以不许说「在你头上 / 在你脚下」这类绝对说法，
    /// 也不指挥玩家往哪走（P1-03：方向是玩家自己按现场判断的）。
    /// </summary>
    public static string MapTrackLayerAbove(double meters) =>
        $"目标这一处还叠着一层，另一点位在它上方 {meters:0.#} 米";

    public static string MapTrackLayerBelow(double meters) =>
        $"目标这一处还叠着一层，另一点位在它下方 {meters:0.#} 米";

    /// <summary>叠层站点的待确认提示（P1-05）：已到平面附近，但楼层没法自动判断。</summary>
    public const string MapTrackConfirmLayer = "已到平面附近，楼层待确认";

    public const string MapTrackConfirmAction = "确认这一站";

    // ===== C3 自定义路线 =====

    public const string RoutePanelTitle = "自定义路线";
    public const string RoutePanelHint = "挑点位加进来，用上移下移排顺序；能存成文件，也能压成一串分享码发给别人。";
    public const string RouteNameLabel = "路线名";
    public const string RouteAddCurrent = "加入当前点位";
    public const string RouteAddHint = "先在左边列表里选一个点位，才能加进路线";
    public const string RouteClear = "清空路线";
    public const string RouteExport = "导出文件";
    public const string RouteImport = "导入文件";
    public const string RouteCopyCode = "复制分享码";
    public const string RoutePasteCode = "从分享码导入";
    public const string RouteCodeLabel = "分享码（复制给别人，或把别人的贴进来）";
    public const string RouteTrackThis = "按这条路线追踪";
    public const string RouteStopUp = "上移";
    public const string RouteStopDown = "下移";
    public const string RouteStopRemove = "删除";
    public const string RouteEmpty = "还没有站点";
    public const string RouteCleared = "路线已清空";
    public const string RouteCodeCopied = "分享码已复制，也填在下面的框里";
    public const string RouteClipboardBusy = "剪贴板被别的程序占着，稍后再试";
    public const string RouteNeedStops = "路线里还没有站点，先加两个再追踪";
    public const string RouteAlreadyDone = "这条路线已经走完，重新点一次从头走";
    public const string RouteExportTitle = "导出路线文件";
    public const string RouteImportTitle = "导入路线文件";
    public const string RouteFileFilter = "星原路线 (*.json)|*.json";
    public static string RouteCount(int count) => $"共 {count} 站";
    public static string RouteCandidate(string? name) => name is null ? RouteAddHint : $"当前点位：{name}";
    public static string RouteStopLine(int index, string name) => $"{index}. {name}";
    public static string RouteStopMoveName(int index, string action) => $"第 {index} 站{action}";
    public static string RouteAdded(string name) => $"已加入：{name}";
    public static string RouteSaved(string file) => $"已存到 {file}";
    public static string RouteLoaded(string name, int count) => $"已导入「{name}」，共 {count} 站";
    public static string RouteTracking(string name) => $"正在按「{name}」追踪";
    // ===== C4 徽标解法 =====

    public const string SolveTitle = "解法";
    public const string SolveLegend = "图例：深色块是障碍，浅色块是起点，绿格是目标格，黄格是亮点，橙点是箱子，紫点是石柱，圆点里的数字是先后顺序";
    public const string SolveEmpty = "这个点位还没有解法示意图";
    public static string SolveKindLine(string kind, string title) => $"{kind} · {title}";
    public static string SolveSteps(int count) => count <= 0 ? "只有站位图，没有先后顺序" : $"共 {count} 步，按数字顺序走";
    public static string SolveBroken(string reason) => $"解法数据读不了：{reason}";

    // ===== 设计图对齐（Q7）：顶栏急停、关于页、任务页台账说明 =====

    public const string EmergencyStop = "紧急停止";
    public const string EmergencyStopTip = "立即停下当前任务并停止采集；任何页面按 F10 也能急停（热键由采集服务注册）";
    // 3-6 能力闸门的两条标准回执：总览与任务页在「不能干活」时统一用它。
    public const string ServiceNotStarted = "先启动服务，再执行任务。";
    public const string TaskAlreadyRunning = "已有任务在运行，请先停止";
    public const string AboutTitle = "关于星原助手";
    public const string AboutLead = "蓝色星原：旅谣 的本机辅助工具：画面采集、任务编排、地图与路线都在本机运行。";
    public const string AboutHotkeyTitle = "紧急停止";
    public const string AboutHotkeyLead = "顶栏红色「紧急停止」在任何页面都能一键停下当前任务；键盘 F10 同样有效，热键由采集服务注册，服务未启动时不生效。";
    public const string AboutShortcutsTitle = "快捷键";
    public const string AboutLicenseTitle = "许可与素材声明";
    public const string AboutLicenseLead = "程序代码许可见仓库 README 许可证一节；随包分发的地图点位与瓦片数据版权归各自权利人，仅用于本工具的功能展示。";
    public const string LabelVersion = "版本";
    public const string LabelDataFolder = "数据目录";
    public static string OpenFolderFailed(string reason) => $"打开数据目录失败：{reason}";
    public const string LedgerAlwaysTitle = "记录运行台账";
    public const string LedgerAlwaysDesc = "运行记录始终写入本地台账，不提供关闭开关；台账位置见「设置与诊断」。";
    public const string LedgerAlwaysValue = "始终记录";
}
