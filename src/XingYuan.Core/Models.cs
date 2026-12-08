using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MapApp;

/// <summary>地图点位（对应 maps/*.json 的一条记录）</summary>
public class MapMarker
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("t")]
    public int Cat { get; set; }

    [JsonPropertyName("sub")]
    public int Sub { get; set; }

    /// <summary>生活采集的物品序号（第三级过滤用，0 表示无）</summary>
    [JsonPropertyName("it")]
    public int Item { get; set; }

    [JsonPropertyName("x")]
    public double X { get; set; }

    [JsonPropertyName("y")]
    public double Y { get; set; }

    /// <summary>世界坐标 X（弹窗显示用，可为空）</summary>
    [JsonPropertyName("wx")]
    public double? Wx { get; set; }

    /// <summary>世界坐标 Z（弹窗显示用，可为空）</summary>
    [JsonPropertyName("wz")]
    public double? Wz { get; set; }

    [JsonPropertyName("n")]
    public string Name { get; set; } = "";

    [JsonPropertyName("icon")]
    public string Icon { get; set; } = "";

    [JsonPropertyName("d")]
    public string Desc { get; set; } = "";

    /// <summary>点位 sid（{fam}.{数字}~{scene}，供网站预计算路线映射）</summary>
    [JsonPropertyName("sid")]
    public string? Sid { get; set; }

    /// <summary>上下层箭头方向：1=上方还有层（箭头朝上），-1=下方还有层（箭头朝下），0=无</summary>
    [JsonPropertyName("ly")]
    public int Ly { get; set; }

    /// <summary>上下层间距（>72 画 2 个箭头，否则 1 个）</summary>
    [JsonPropertyName("lg")]
    public int Lg { get; set; }

    /// <summary>最低难度档（kiboHabitat，对齐网站 rowTierOk；null=无限制）</summary>
    [JsonPropertyName("minLv")]
    public int? MinLv { get; set; }

    /// <summary>最高难度档（kiboHabitat，null=无限制）</summary>
    [JsonPropertyName("maxLv")]
    public int? MaxLv { get; set; }

    /// <summary>出口点地图坐标 X（oculus end 字段，一端无点位 -> 路线虚线）</summary>
    [JsonPropertyName("ex")]
    public double? Ex { get; set; }

    /// <summary>出口点地图坐标 Y</summary>
    [JsonPropertyName("ey")]
    public double? Ey { get; set; }

    /// <summary>解法文字（exploreChallenge，如「视角02左下」）</summary>
    [JsonPropertyName("solve")]
    public string? Solve { get; set; }

    /// <summary>解法视角图（[视角编号, 水平角, 俯仰角, null]，弹窗绘制视角方向 SVG）</summary>
    [JsonPropertyName("solveView")]
    public List<double?>? SolveView { get; set; }

    /// <summary>解法踏板路径（[[dx,dz,jump],...]，弹窗绘制走位路线 SVG）</summary>
    [JsonPropertyName("solvePath")]
    public List<List<double>>? SolvePath { get; set; }

    /// <summary>解法点位图（[[dx,dz,序号],...]，按序号点亮的圆圈图；火盆点燃顺序 / 祭坛 switch）</summary>
    [JsonPropertyName("solveMap")]
    public List<List<double>>? SolveMap { get; set; }

    /// <summary>祭坛石柱解法（每根一根柱子：k 种类、x/z 相对偏移、no 编号）</summary>
    [JsonPropertyName("altar")]
    public List<AltarStep>? Altar { get; set; }

    /// <summary>推箱解法棋盘（c 格子 / g 目标 / b 箱子 / o 障碍 / f 朝向 / s 步骤）</summary>
    [JsonPropertyName("solvePushbox")]
    public PushboxSolve? SolvePushbox { get; set; }
}

/// <summary>祭坛单根石柱（网站 entityExtra.challenge 的 altar 行）。
/// k=fight/activate/rotate/pedal/switch/pushbox；c=rotate 的档位行 [[dx,dz,上,中,下],...]；
/// s 随 k 不同：pedal/switch 为 [[dx,dz,序号],...] 点序列，pushbox 为推箱棋盘对象。</summary>
public class AltarStep
{
    [JsonPropertyName("k")]
    public string K { get; set; } = "";

    [JsonPropertyName("n")]
    public int? N { get; set; }

    [JsonPropertyName("c")]
    public List<List<double>>? C { get; set; }

    /// <summary>相对点位的世界偏移 X（多根石柱画方位图用）</summary>
    [JsonPropertyName("x")]
    public double X { get; set; }

    /// <summary>相对点位的世界偏移 Z（多根石柱画方位图用）</summary>
    [JsonPropertyName("z")]
    public double Z { get; set; }

    /// <summary>石柱编号（单根时也作标题「no/of 根」）</summary>
    [JsonPropertyName("no")]
    public int? No { get; set; }

    /// <summary>总根数（单根标题用）</summary>
    [JsonPropertyName("of")]
    public int? Of { get; set; }

    [JsonPropertyName("g")]
    public long? G { get; set; }

    /// <summary>种类相关载荷（pedal/switch：[[dx,dz,序号],...]；pushbox：推箱棋盘对象）</summary>
    [JsonPropertyName("s")]
    public JsonElement? S { get; set; }
}

/// <summary>推箱棋盘（网站 solvePushbox：c=可走格 [[x,y],...] / g=目标格 / b=箱子 / o=障碍 [[x,y,是否墙],...] / f=[fx,fz] 朝向 / s=步骤）。
/// 步骤行：["p", 箱编号, x, z] 推箱（第 3/4 位符号给方向），["t", 序号] 切换。</summary>
public class PushboxSolve
{
    [JsonPropertyName("c")]
    public List<List<double>>? C { get; set; }

    [JsonPropertyName("g")]
    public List<List<double>>? G { get; set; }

    [JsonPropertyName("b")]
    public List<List<double>>? B { get; set; }

    [JsonPropertyName("o")]
    public List<List<double>>? O { get; set; }

    [JsonPropertyName("f")]
    public List<double>? F { get; set; }

    [JsonPropertyName("s")]
    public List<List<JsonElement>>? S { get; set; }
}

/// <summary>点位分类（对应 maps/categories.json）</summary>
public class Category
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("icon")]
    public string Icon { get; set; } = "";

    /// <summary>是否支持「已探索」按钮（对应网站 once/explored 标记）</summary>
    [JsonPropertyName("explored")]
    public bool Explored { get; set; }

    [JsonPropertyName("subcategories")]
    public List<SubCategory> Subcategories { get; set; } = new();
}

public class SubCategory
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("icon")]
    public string Icon { get; set; } = "";

    /// <summary>第三级（生活采集的物品），其它分类为空</summary>
    [JsonPropertyName("items")]
    public List<SubItem> Items { get; set; } = new();
}

/// <summary>图例第三级：具体物品</summary>
public class SubItem
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("icon")]
    public string Icon { get; set; } = "";
}

/// <summary>地图元信息（maps/meta.json）</summary>
public class MapMeta
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("size")]
    public int Size { get; set; }

    [JsonPropertyName("file")]
    public string File { get; set; } = "";

    [JsonPropertyName("markers")]
    public string Markers { get; set; } = "";

    /// <summary>P1 定位底图（match/*.jpg）；旧数据包没有该字段。</summary>
    [JsonPropertyName("match")]
    public MapMatchInfo? Match { get; set; }

    /// <summary>P1 显示瓦片清单；旧数据包没有该字段。</summary>
    [JsonPropertyName("display")]
    public MapDisplayInfo? Display { get; set; }
}

public class MapMatchInfo
{
    [JsonPropertyName("file")]
    public string File { get; set; } = "";

    [JsonPropertyName("size")]
    public int Size { get; set; }

    [JsonPropertyName("hash")]
    public string Hash { get; set; } = "";
}

public class MapDisplayInfo
{
    [JsonPropertyName("root")]
    public string Root { get; set; } = "";

    [JsonPropertyName("hash")]
    public string Hash { get; set; } = "";

    [JsonPropertyName("tileSize")]
    public int TileSize { get; set; }

    [JsonPropertyName("levels")]
    public int Levels { get; set; } = 3;

    [JsonPropertyName("grid")]
    public int Grid { get; set; } = 8;

    [JsonPropertyName("source")]
    public string Source { get; set; } = "";
}

/// <summary>预设路线（对应 maps/routes.json 的一条）</summary>
public class RouteDef
{
    [JsonPropertyName("key")]
    public string Key { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("icon")]
    public string Icon { get; set; } = "";

    [JsonPropertyName("desc")]
    public string Desc { get; set; } = "";

    [JsonPropertyName("color")]
    public string Color { get; set; } = "#7fb8ff";

    [JsonPropertyName("count")]
    public int Count { get; set; }

    /// <summary>各场景的点位数量</summary>
    [JsonPropertyName("counts")]
    public Dictionary<string, int> Counts { get; set; } = new();

    /// <summary>场景 key -> 点位 id 列表</summary>
    [JsonPropertyName("markers")]
    public Dictionary<string, List<long>> Markers { get; set; } = new();

    /// <summary>场景 key -> 连线（每条线是一串地图坐标点），兼容旧数据</summary>
    [JsonPropertyName("lines")]
    public Dictionary<string, List<List<double[]>>> Lines { get; set; } = new();

    /// <summary>场景 key -> 路段列表（按地区 region 分组，每个地区一个 seg，独立颜色/线型）</summary>
    [JsonPropertyName("segs")]
    public Dictionary<string, List<RouteSeg>> Segs { get; set; } = new();

    /// <summary>场景 key -> 星脉节点分组（本场景 transfer 传送点，作为路线锚点）</summary>
    [JsonPropertyName("starvein")]
    public Dictionary<string, List<RouteSeg>> Starvein { get; set; } = new();
}

/// <summary>路线路段（对齐网站 seg：按地区分组，独立颜色与线型）。</summary>
public class RouteSeg
{
    /// <summary>地区 id（area id）</summary>
    [JsonPropertyName("region")]
    public string Region { get; set; } = "";

    /// <summary>地区名称（对齐网站 z9_bn 的 area name）</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    /// <summary>该路段颜色（对齐网站 z9_b 色板取色）</summary>
    [JsonPropertyName("color")]
    public string Color { get; set; } = "#7fb8ff";

    /// <summary>该路段包含的点位 id</summary>
    [JsonPropertyName("markerIds")]
    public List<long> MarkerIds { get; set; } = new();

    /// <summary>该路段的连线（多条，每条是一串地图坐标点）</summary>
    [JsonPropertyName("lines")]
    public List<List<double[]>> Lines { get; set; } = new();

    /// <summary>
    /// 分段颜色：与 Lines 一一对应（外部导入的路线由多段组成，每段自己的颜色）。
    /// 为空表示整条路段都用 Color 画。
    /// </summary>
    [JsonPropertyName("lineColors")]
    public List<string> LineColors { get; set; } = new();

    /// <summary>是否虚线（跨地图传送点 sceneBorderTransfer 用虚线）</summary>
    [JsonPropertyName("dashed")]
    public bool Dashed { get; set; }

    /// <summary>顺序点位 id（对齐网站 seg 的 o，预计算最优路径顺序）</summary>
    [JsonPropertyName("order")]
    public List<long> Order { get; set; } = new();

    /// <summary>起始星脉节点 id（对齐网站 seg 的 s，可为 null）</summary>
    [JsonPropertyName("start")]
    public long? Start { get; set; }

    /// <summary>中转星脉节点 id 列表（对齐网站 seg 的 v，长度=order-1，null 表示不中转）</summary>
    [JsonPropertyName("vias")]
    public List<long?> Vias { get; set; } = new();

    /// <summary>星脉节点坐标（仅星脉节点分组使用）</summary>
    [JsonPropertyName("starvein")]
    public List<double[]> Starvein { get; set; } = new();

    /// <summary>星脉节点名称（仅星脉节点分组使用）</summary>
    [JsonPropertyName("starveinNames")]
    public List<string> StarveinNames { get; set; } = new();
}

/// <summary>地区名称标注（对应 maps/places.json）</summary>
public class Place
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("scene")]
    public int Scene { get; set; }

    [JsonPropertyName("x")]
    public double X { get; set; }

    [JsonPropertyName("y")]
    public double Y { get; set; }

    [JsonPropertyName("zoom")]
    public double Zoom { get; set; } = 0.5;
}

/// <summary>难度配置（对应 maps/difficulty.json）</summary>
public class DifficultyConfig
{
    [JsonPropertyName("names")]
    public Dictionary<string, string> Names { get; set; } = new();

    [JsonPropertyName("tiers")]
    public Dictionary<string, List<int>> Tiers { get; set; } = new();
}

/// <summary>自定义标记</summary>
public class CustomMarker
{
    public long Id { get; set; }
    public string Map { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public string Name { get; set; } = "";
    public string Note { get; set; } = "";
    public long Ts { get; set; }
}

/// <summary>导出数据（导入/导出 JSON）</summary>
public class ExportData {
    public FeaturedProgress? Featured { get; set; }
    public string Type { get; set; } = "星原地图助手-导出";
    public int Version { get; set; } = 1;
    public string ExportedAt { get; set; } = "";
    public Dictionary<string, List<long>> Collected { get; set; } = new();
    public Dictionary<string, List<long>> Starred { get; set; } = new();
    public List<CustomMarker> CustomMarkers { get; set; } = new();

    // 应用设置（持久化）
    public AppSettings? Settings { get; set; }
}

/// <summary>应用持久化设置</summary>
public class AppSettings
{
    /// <summary>是否在启动时自动开启定位</summary>
    public bool AutoLocator { get; set; } = true;

    /// <summary>
    /// 手动指定的游戏进程名（不含 .exe，空 = 自动识别）。
    /// 游戏改名、启动器和游戏同名窗口抢焦点、或多开时自动识别会挑错窗口，
    /// 由用户在「快捷设置 → 游戏窗口 → 选择」里指定后固定使用。
    /// </summary>
    public string GameProc { get; set; } = "";

    /// <summary>分类可见性：key "t{catId}" 或 "t{catId}:s{subId}" -> bool</summary>
    public Dictionary<string, bool> Visibility { get; set; } = new();

    /// <summary>「默认」筛选快照：用户手动勾选的筛选记录（点「默认」时恢复）</summary>
    public Dictionary<string, bool> DefaultVisibility { get; set; } = new();

    /// <summary>上次使用的地图</summary>
    public string LastMap { get; set; } = "200";

    /// <summary>窗口是否置顶（默认关闭，需要时再开）</summary>
    public bool Topmost { get; set; } = false;

    /// <summary>是否锁定视角（地图中心跟随玩家、禁止拖拽、箭头不旋转、定位不自动切地图）</summary>
    public bool LockView { get; set; } = false;

    /// <summary>星溯难度等级（1..7）</summary>
    public int DiffLevel { get; set; } = 1;

    /// <summary>当前选中路线 key（空 = 未选）</summary>
    public string? RouteKey { get; set; }

    /// <summary>路线详情页各地区(region)收起/展开状态记忆：key=region -> bool（true=展开显示）</summary>
    public Dictionary<string, bool> RouteRegionVisible { get; set; } = new();

    /// <summary>「标记已探索/已星结」统一快捷键（Key 名称字符串，空=未设置）。按点位分类自动判定标记类型。</summary>
    public string MarkHotkey { get; set; } = "";

    /// <summary>鼠标穿透是否开启（开启后本窗口不接收鼠标，点击/滚轮直通下面的游戏）</summary>
    public bool ClickThrough { get; set; } = false;

    /// <summary>鼠标穿透开关快捷键（Key 名称字符串）。默认 F8，保证开启后还能用键盘关回来。</summary>
    public string PassHotkey { get; set; } = "F8";

    /// <summary>窗口置顶开关快捷键（Key 名称字符串，空=未设置）。</summary>
    public string TopHotkey { get; set; } = "";

    /// <summary>定位跟随开关快捷键（Key 名称字符串，空=未设置）。</summary>
    public string LocHotkey { get; set; } = "";

    /// <summary>靠近图标弹提示条开关快捷键（Key 名称字符串，空=未设置）。在关闭与上次的透明度之间切换。</summary>
    /// <remarks>提示条改由「提示条」数字输入框直接控制透明度后，已从快捷键注册表摘除；字段保留只为了忽略旧 data.json 里的残留值。</remarks>
    public string PreviewHotkey { get; set; } = "";

    /// <summary>图标大小档位：0=小(0.85) / 1=中(1.0，默认) / 2=大(1.8)，相对 MarkerRadius*IconScale 的系数。</summary>
    public int IconSizeLevel { get; set; } = 1;

    /// <summary>路线列表「我的路线」区块是否收起（收起后只剩标题行）。</summary>
    public bool MyRoutesCollapsed { get; set; }

    /// <summary>路线列表「内置路线」区块是否收起。</summary>
    public bool BuiltinRoutesCollapsed { get; set; }

    /// <summary>锁定视角开关快捷键（Key 名称字符串，空=未设置）。</summary>
    public string LockHotkey { get; set; } = "";

    /// <summary>底部提示条底色 / 描边的透明度（0~100，百分比，0 = 关闭提示条）。文字与图标始终不透明。</summary>
    public int LocTipOpacity { get; set; } = 85;

    /// <summary>鼠标穿透挖洞半径（像素，40~400）。穿透开启时以光标为圆心把窗口挖空，直接看到并操作游戏。</summary>
    public int HoleRadius { get; set; } = 120;

    /// <summary>穿透时地图不透明度（25~95，百分比）。窗口整体半透明，底图再按这个值叠淡，路线/点位保持清晰。</summary>
    public int MapOpacity { get; set; } = 55;

    /// <summary>穿透时整窗不透明度（35~95，百分比）。直接控制 Window.Opacity，地图与面板一起变淡。</summary>
    public int WindowOpacity { get; set; } = 62;

    /// <summary>当前追踪的点位 id（空 = 未追踪）。</summary>
    public long? TrackMarkerId { get; set; }

    /// <summary>追踪点位所在地图 key（切图离开该地图时追踪徽标隐藏，切回后恢复）。</summary>
    public string TrackMap { get; set; } = "";

    /// <summary>玩家箭头到达追踪目标附近（约 6 游戏米）时自动停止追踪（快捷设置里可关）。</summary>
    public bool TrackAutoStop { get; set; } = true;

    /// <summary>是否处于路线追踪模式（沿路线顺序自动逐个追踪未探索点位，关闭或路线完成后落盘为 false）。</summary>
    public bool RouteTrack { get; set; } = false;

    /// <summary>在线更新清单地址（update.json 的完整 URL）。默认走官方 Gitee 仓库，绿色版用户无需手动填写。</summary>
    public const string DefaultUpdateManifestUrl = "https://gitee.com/ziseng/lanyuan-tools/raw/master/update.json";

    public string UpdateManifestUrl { get; set; } = DefaultUpdateManifestUrl;

    /// <summary>启动后是否静默检查更新（发现新版本只提示，不自动安装）。</summary>
    public bool AutoCheckUpdate { get; set; } = true;
}


