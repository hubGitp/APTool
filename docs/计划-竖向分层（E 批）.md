# 计划：竖向分层（E 批）

> 本文既是方案，也是**中途交接件**。当前代码改到一半（有一个文件是坏的），接手时先看第三节「已完成」与第四节「必须先修」。
> 口径来源：2026-12-11 用户批准「先做甲（补高度 + 同址多层 + 到达提示），再做乙（分层高度场 + 高度跟踪器）」，**不做丙（读游戏内存）**。

## 一、要解决的问题

我们判断不了点位「在头上还是在脚下」，缺口只有一个：**玩家高度**。

- 定位走屏幕小地图匹配（`MinimapLocator`），只输出平面 (x, z)，永远拿不到玩家 Y。
- 地图包点位原本也只有 (x, z)，因为上游 `maps/<id>.json` 把 `wy` 丢掉了。

所以分两步：先把点位的高度补回来（甲），再用高度场推断玩家在哪一层（乙）。甲不依赖乙，可以先上线。

## 二、数据依据（全部实测，不是估算）

### 1. 点位高度 `wy` 在站点快照里，且能 100% 关联

站点快照 `D:\星原地图助手\sync\mapdata.json`（apmap/3，列式 `$col` + `c`）：

- 16 类合计 **8423** 行，带 `wy` 的 **6825** 行（81%）。
- 不带 `wy` 的只有两类：`mark` 16 行、`kiboHabitat` 1582 行。
- 用展示层 `sid` 关联，逐图命中率 **100%**：

| 图 | 点位数 | sid 命中 | 带 wy |
|---|---|---|---|
| 100 新芽山谷 | 4699 | 4699 | 3928 |
| 101 弗利斯城邦 | 3613 | 3613 | 2792 |
| 200 夏露露村 | 109 | 109 | 105 |
| 701 云海空域 | 2 | 2 | 0 |
| 合计 | 8423 | 8423 | **6825** |

关联键用 `sid` 字符串（如 `gather.200874~100`、`transfer.1000001`），不按 id、不按名称。同时用 `wx/wz` 做 0.5 米容差校验，防站点改版后错位。

### 2. 真正需要判断上下层的位置很少

10 米网格 + 高差 > 6 米统计（这批数据一次跑出来的判据，也是 `MapVertical` 的阈值来源）：

| 场景 | 点位数 | 带高度 | 叠置簇 | 有歧义的点位对 |
|---|---|---|---|---|
| 100 | 4679 | 3908 | 76 | 247 |
| 101 | 3406 | 2585 | 14 | 30 |
| 200 / 701 | 8 | 2 | 0 | 0 |

最极端一处：同一片 10 米内两个 gather，高度 108.5 m 与 302.9 m，**相差 194.4 m**（山脚 vs 山腰）。这就是真机验收的对照组。

### 3. 乙需要的分层数据在 apc 里，但标定没做完

- `nav_meshes.json`：场景 100 有 3 个 plane（= 3 层）、101 有 2 个、200/701 单层，links 百万级。
- 站点 `terrain`：4 张 32 m 栅格（base64 裸字节、无压缩，高度 = `min + 字节 × step`，合计约 34 KB），但与 apc 3D 点位对齐误差**中位 19.6 m**，朝向/基准未标定 → 现在直接当高度场用会误判。
- apc 里有 145 个带 `[x,y,z]` 的 3D 点位，可当标定样本（暴力搜翻转/转置/基准）。
- 本机 `python` 有 numpy 2.5.5，`npz` 可解；**未搭建**解析管线。

## 三、已完成（工作区未提交）

`git status` 应看到 4 个文件的改动（3 改 + 1 新增）：

| 文件 | 改了什么 |
|---|---|
| `src/XingYuan.Core/Maps/MapPackage.cs` | `MapPoint`/`MapTeleport` 各加 `double? Y = null`（**加在参数表末尾**，不动既有位置参数调用）；`Normalize` 用新增的 `RoundHeight` 取整；`ToJson` 只在非 null 时写 `"y"`；`Parse` 用新增的 `ReadOptionalNumber` 读回。`SchemaVersion` 仍为 1（可选字段，老产物照样读）。 |
| `src/XingYuan.Core/Maps/MapSource.cs` | 读 `points.json` / `teleports.json` 时带出 `y`（新增 `OptionalNumber`）。 |
| `src/XingYuan.Core/Maps/MapDisplayLayer.cs` | `MapDisplayMarker` 末尾加 `double? Wy = null`；JSON 键 `wy` 只在非 null 时写；`Parse` 用新增的 `ReadOptionalDouble` 读回。像素 `x/y` 语义不变。 |
| `src/XingYuan.Core/Maps/MapVertical.cs` | **新增（已修复，见第四节）**。定稿内容：`VerticalSide{Unknown,Same,Above,Below}`、`VerticalRelation(Side,Delta)`、`VerticalNeighbor(Id,DeltaY)`、`MapVertical.Judge(pointY, refY, sameLevel=2)`、`MapVertical.Stack(points)` 建 `MapStackIndex`（`StackRadiusMeters=10`、`StackDeltaMeters=6`、网格哈希、邻居按 \|ΔY\| 降序再按 id，保证确定性）、`MapStackIndex.NeighborsOf/NearestAbove/NearestBelow/StackedPoints`。 |

## 四、已修复：曾把 `MapVertical.cs` 结构写坏

交接时最该知道的一条：`MapVertical.cs` 在一次按行号的编辑里，把 `MapVertical` 类的收尾 `}` 覆盖成了 `MapStackIndex` 的构造函数，结果 `MapStackIndex` 被嵌进静态类，构造函数还是 `private`，`MapVertical.Stack` 调不到（CS0122）。

已修：收尾 `}` 还原、构造函数改 `internal`。`dotnet build src\XingYuan.Core\XingYuan.Core.csproj -c Release` 现在是 **0 警告 0 错误**。

教训（留给后续批次）：本仓 `AGENTS.md` 要求同一文件同一轮最多一次写入、失败一次就换策略；新文件的后续微调**整份重写比按行号打补丁可靠**。

## 五、甲已完成（2026-12-11 收尾，工作区仍未提交）

甲的两步都落地并验过，下面是完成记录与实测结果。

### 1. 转换器补 `wy`（甲的第 1 步）✓

| 文件 | 改了什么 |
|---|---|
| `tests/XingYuan.Tests.Smoke/MapSiteSnapshot.cs`（新增） | apmap/3 列式快照解析：`Load`/`Parse`/`TryGet`/`Match`/`Count`/`HeightCount`，行数取最长列；坐标容差 0.5 米；错误码 `source-missing`/`bad-json`。 |
| `tests/XingYuan.Tests.Smoke/MapConvert.cs` | `MapConvertRequest` 末尾加 `SiteSnapshot`；`sid` 命中且 `Δwx`、`Δwz` 各 ≤ 0.5 米才写 `y`/`wy`；坐标不一致记「跳过」不写高度；汇总输出「带高度 X/Y」。 |
| `tests/XingYuan.Tests.Smoke/MapCli.cs` | `--site <path>`，并打印带高度汇总。 |
| `scripts/import-mapdata.ps1` | `-Site`（默认站点快照）；不存在就打印中文提示并跳过。正文保持 ASCII，中文走参数。 |
| `tests/XingYuan.Tests.Smoke/MapConvertAssertions.cs` | 夹具加列式 `site/snapshot.json`；第 12 节断言覆盖：sid 命中补高度、缺 `wy` 不伪造、坐标不一致跳过、汇总计数、传送锚点高度、展示层 `wy`、带快照幂等、两种错误码。 |

### 2. App 侧（甲的第 2、4 步）✓

| 文件 | 改了什么 |
|---|---|
| `src/XingYuan.App/Pages/MapPage.Vertical.cs`（新增 partial） | 载入地图后建同址多层索引；详情高度行与同址提示、列表尾注（↑/↓ 徽标 + 「高 X 米」）、追踪接近提示；提示阈值 15 米 / 5 米，每个目标只提示一次。 |
| `src/XingYuan.App/Maps/MapTileCanvas.cs` | 新增 `SetStacks(ISet<string>?)`；叠置点位右上角一枚小三角，一次 `StreamGeometry` 画完，图标模式下也照画。 |
| `src/XingYuan.App/Pages/MapPage.xaml`、`MapPage.xaml.cs` | 详情卡加「高度」组（`HeightText`/`StackText`，无同址时收起）；建行前重建索引；列表副标题追加尾注；追踪栏改用接近提示。 |
| `src/XingYuan.App/UiText.cs` | 新增「批次 E：竖向分层」11 条文案，界面零英文。 |
| `tests/XingYuan.Tests.Smoke/MapVerticalAssertions.cs`（新增，冒烟第 41 组） | 三态与 NaN/∞、容差边界（2 米含等号、可调 5 米）、6 米分层、同址簇、邻居顺序确定性、最近上/下层、空索引。 |

两条偏差，都是口径问题，不是缩水：

- **追踪提示不说「在你头上」**：`AppState` 只有平面位置、没有玩家高度，所以提示只写「目标这一处还叠着一层，在它上方 / 下方 X 米；到了附近仍看不见就找入口绕上去 / 绕下去」。这是甲阶段的硬边界。
- **`mark` 与 `kiboHabitat` 显示「高度未知」**：这两类上游没有 `wy`（16 + 1582 行），界面不拿 0 顶替，也不把它们当成同一层。

### 3. 乙（下一批，仍按原计划）

apc `npz` → 每场景每层高度场（2 米网格，压缩后几十 KB，进地图包）→ 玩家层推断（可走层唯一就取它；多层用高度连续性约束，不读内存）→ 层判定接入 `MapVertical.Judge`。

### 4. 收尾门禁（2026-12-11 全部通过）

- `dotnet build XingYuan.slnx -c Release`：**0 警告 0 错误**。
- 全量冒烟：`ok = 1271`，`ALL PASSED`（基线 1226，新增 45 条）。
- `scripts/verify-themes.ps1`：12 个 XAML / 138 个键 / 467 处引用，**零 ERROR**。
- 真实数据（`scripts/import-mapdata.ps1`，默认源与默认产物）：`带高度 6825/8423`，与第二节实测口径逐位一致；`--map-verify` 清单自检通过。
- 幂等：`100/101/200/701` 产物 sha256 `aa2574e1…` / `9692e6a0…` / `d36a29a2…` / `53120c8f…`，换目录连跑两次逐字节一致（`manifest.json` 也一致）。
- 真实数据核对叠置：100 图 3928 个带高度点位里 631 个存在上下叠置，最极端一对高差 **194.4 米**（就是第二节留下的对照组）；101 图最极端 111.3 米，200 图 1 对 37.7 米，701 图无。
- 一轮只读审查之后又修了 6 处：追踪提示「每个目标只提示一次」改成按集合记录并在取消追踪/换目标/换图时清空；`StackNote` 原来会把「在其下方」打成负数（已改绝对值，并改取最近的一层）；`MapVertical.Stack` 过滤非有限高度（NaN/∞ 不再把同址点位拖成叠置）；换到坏图时清掉同址索引与画布小三角；`sid` 兼容数字（原来是纯字符串，数字 sid 会静默丢高度）；「高度未知」文案不再说成「这批点位都没带高度」。另补两条断言锁住跨 10 米格子边界与 NaN/∞（1271 = 1269 + 2）。
- 还没做、已记录：真机截图对照（要人开游戏跑一遍追踪）；`MapDisplayLayer.Wy` 目前没有读取方（详情/列表读的是包里的 `y`），后续要么删掉要么只当诊断用；`MapPage.Vertical.cs` 的提示/尾注逻辑没有断言（App 项目不进冒烟，要抽成 Core 纯函数才能测）；`MapConvert.ConvertOne` 里补高度那段可以再抽成独立方法；`VerticalRelation`/`Judge` 是给乙阶段预留、当前只有冒烟在用。改动**未提交**，等确认后一起提交。

## 六、明确不做

- 不读游戏内存、不做进程注入。
- 不改 `SchemaVersion`，不重排既有 JSON 字段顺序（会打破「两次导入逐字节一致」）。
- 不把第三方数据/图标/资源提交进 git（`data/map/import/` 已 `.gitignore`）。
- 不在甲阶段猜玩家所在层：没有参照高度就说「高度未知」，不用 0 代替。
