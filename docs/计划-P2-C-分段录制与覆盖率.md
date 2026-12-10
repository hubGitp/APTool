# 计划 P2-C：分段录制与扫图覆盖率（2-4 + 2-8）

> 级别：L2（在已有整段录制/回放（0-6）与路线模型（2-3）之上加一层台账与网格，不引入新依赖）。
> 上游见 [计划-P2-能自动跑图.md](计划-P2-能自动跑图.md)，前置批次 [P2-A](计划-P2-A-地图与导航数据.md)、[P2-B](计划-P2-B-路线执行器.md)。
> 状态：已实现，本批两组断言（`SegmentAssertions` 32 条 + `CoverageAssertions` 52 条）实跑全绿；真机项见第 5 节，标注为**未验证**。

## 1. 要解决什么

P2-B 之后机器能沿一条路线自己走了，但路线本身还是「一条整段的坐标表」：第 7 段录歪了就得整条重录，
而且没人说得清「这张图今天到底扫了多少」。做完之后外部表现是：

- **只重录坏的那一段**：段台账以「路线 + 段序号」为键，重录第 7 段只改第 7 段，
  段数不变、版本号 +1、被覆盖次数 +1，前 6 段一个字都不动。
- **拼线不许少一截**：用台架拼路线时缺哪一段就报 `segment-missing:<index>`，
  绝不产出一条「看着完整、跑起来只走到一半就报到达」的路线。
- **能循环**：段顺序交给一个最小循环队列，走到末尾回卷到 0，配合 `LoopCount` 跑圈。
- **扫图有数字**：走过的位置按出行方式铺成格子（步行走 35 米、骑行走 100 米），
  算出「已扫格 / 总格」的百分比；同一张图想对比「今天扫了多少」有个可比的数。
- **每天 04:00 重来**：按本地墙钟 04:00 切日，03:59:59 还算昨天，04:00:00 算今天；
  切日幂等，同一天反复调用只在第一次清空。
- **按错了能撤**：标记能撤，**清空也能撤** —— 否则按错一次就丢一天的扫图记录。

## 2. 改动范围与复用

新增（纯计算 + JSON 落盘，AOT 友好，无反射、无第三方依赖）：

| 文件 | 职责 |
| --- | --- |
| `src/XingYuan.Core/Recording/SegmentBook.cs` | 段台账：`RecordedSegment`（Id/RouteId/SegmentIndex/Version/ReplacedCount/Segment/RecordedAtUtc/Note）、`Upsert`（单段重录）、`Get`/`Remove`/`List`/`Order`/`Count`、`ToRoute` 拼线、`NextCyclic` 循环队列、确定性 `Save`/`Load`/`Parse`（`segment-book-bad:*`） |
| `src/XingYuan.Core/Exploration/CoverageMap.cs` | 覆盖率：`CoverageMode`（Walking/Riding）、`CoverageOptions`（5m 格 / 35m / 100m）、`Mark`/`MarkAt`、`CoveredCells`/`CoveragePercent`、`DayKeyAt`（04:00 切日）、`ResetIfNewDay`/`Reset`、`Undo`、确定性 `Save`/`Load` |
| `tests/XingYuan.Tests.Smoke/SegmentAssertions.cs` | 单段重录、拼线交给 `RouteExecutor` 走通、缺段报错、循环队列、台账往返 |
| `tests/XingYuan.Tests.Smoke/CoverageAssertions.cs` | 35m/100m 几何预期、骑行 ⊇ 步行、04:00 边界、撤销（含撤销重置）、状态往返 |

**复用，不重写**：

- 路线模型：`Navigation.RouteModel`（`RoutePoint`/`RouteSegment`/`RouteDefinition`）与 `Navigation.RouteExecutor`（拼出来的路线直接进执行器跑）。
- 三位小数规整：`Maps.MapPackage.Round` —— 与地图产物同一套精度（1mm），把 double 噪声挡在盘外。
- 确定性 JSON 写法：沿用 P2-A 的做法（`JsonNode` 手工建树 + `UnsafeRelaxedJsonEscaping` + LF + 结尾一个换行），不用反射式序列化。
- 历史录制基建：`Replay.Recording` / `ReplayFrameSource` / `InputBackends`（0-6）一行没动；本批的段台账只存**坐标与段定义**，不存像素，两者通过「路线 id + 段序号」关联，不重复造字节流。
- 断言骨架：`tests/XingYuan.Tests.Smoke/*Assertions.cs` 的 `Run(Action<bool,string>)` 约定，只在 `Program.cs` 加两行注册。

**本期不做**：像素级轨迹回放（段台账只放坐标）；真机仪表读数（朝向/速度）；跨时区与夏令时；
覆盖率的可视化（覆盖层是 2-5 的事）；按区域（`MapRegion`）统计覆盖率；撤销栈跨进程上限（现在不设上限，原因是单次扫图动作的格子数有限）。

## 3. 关键取舍

| 取舍 | 选项 | 结论与理由 |
| --- | --- | --- |
| 段台账的键 | 段 id vs (路线 id, 段序号) | 选后者：重录时新段的 id 必然变，用 id 当键等于「每次重录都新增一条」，`Count` 会越滚越大 |
| 覆盖格的判据 | 格心在半径内 vs 格子与圆相交 | 格心在半径内：相交判据会把圆周上那圈格子算进来，同一位置两次扫图结果不稳定 |
| 网格 | 复用 `Navigation.NavGrid` vs 自建 5 米格 | 自建：`NavGrid` 的 `ToCell/ToWorld` 写死「一格 = 1 米」，改成 5 米要动 P2-A/P2-B 的门禁面；自建 5 米格代价只有 30 行 |
| 格大小 | 1 米 vs 5 米 | 5 米：35 / 100 都能整除，整图格数少 25 倍（512 米见方 = 1 万格而不是 26 万格）；1mm 级的扫图精度对「今天扫了多少」没有意义 |
| 覆盖率的分子分母 | 已扫格 / 可走格 vs 已扫格 / 网格总格 | 网格总格：可走格要依赖 2-2 的烘焙产物，覆盖率组件不该被地图数据卡住；代价是水面/障碍也进分母（见未验证项） |
| 每日重置 | 读系统时钟 vs 调用方传入时刻 | 调用方传入 `DateTimeOffset`：整组断言可以离线跑 03:59:59 / 04:00:00 / 次日 02:00 这些边界，不依赖跑测试的是哪个钟点 |
| 撤销栈内容 | 快照整张覆盖率 vs 记「本次新增的格」 | 记增量：一次骑行只存 ~1264 个格序号而不是 57600 个布尔；撤销重置时存「被清掉的格」，两条路径共用一种记录 |
| 撤销重置 | 不允许 vs 允许 | 允许：「跨日自动清空」与「用户手按清空」走同一个动作，误触就丢一天，必须能回退 |
| 拼线的段数 | 由已录段推导 vs 调用方声明 | 两者都要：声明（`segmentCount`）才是真相，推导只能发现中间的洞 —— 见评审 C-1 |

异常边界：台账缺段报 `segment-missing:<index>`、声明段数少于实录报 `segment-count-mismatch:<n>`、
空队列取段报 `segment-order-empty`、坏文件报 `segment-book-bad:<detail>`（`bad-json` / `schema-unsupported` / `duplicate-segment` / `missing` / `unknown-kind`）；
覆盖率坏文件报 `coverage-bad:<detail>`（同上几种 + `cell-out-of-range`）。**两种坏文件都不会返回半份状态。**

## 4. 用起来是什么样

```csharp
var book = new SegmentBook();
book.Upsert(new RecordedSegment("rec-1", "route-farm", 0, segment0, "2025-03-09T01:00:00Z", "首录"));
book.Upsert(new RecordedSegment("rec-2", "route-farm", 1, segment1, "2025-03-09T01:10:00Z", null));
book.Upsert(new RecordedSegment("rec-2b", "route-farm", 1, segment1Fixed, "2025-03-09T02:00:00Z", "第 2 段重录")); // 段数不变、Version=2
book.Save(Path.Combine(dataDir, "segments.json"));

var route = book.ToRoute("route-farm", "农场循环", "starter-plain", loopCount: 2, segmentCount: 2);
var decision = new RouteExecutor(route, navGrid).Advance(position, facing, nowSeconds);
```

```csharp
var coverage = new CoverageMap("starter-plain", width: 240, height: 240, originX: -600, originZ: -600,
    dayKey: CoverageMap.DayKeyAt(DateTimeOffset.Now));
coverage.MarkAt(new Vec2(120, 35), CoverageMode.Riding, DateTimeOffset.Now); // 跨日会先清空再标记
Console.WriteLine($"{coverage.CoveragePercent:0.00}%（{coverage.CoveredCells}/{coverage.TotalCells} 格）");
coverage.Undo(); // 撤销刚才那笔；Undo 对「清空」同样生效
coverage.Save(Path.Combine(dataDir, "coverage.json"));
```

## 5. 验收

| 项 | 判据 | 本次结果 |
| --- | --- | --- |
| 单段重录 | 同 Route+Index 覆盖后 `Count` 不变、`Version` +1、`ReplacedCount` +1、`Segment` 是新内容 | 通过：1 条 → 1 条，Version 1→2，ReplacedCount 0→1 |
| 组线能跑 | 录两段拼成 `RouteDefinition` 交给执行器走出 `arrived` | 通过：238 帧 / 23.7s，终点误差 **2.47m**（到达半径 2.5） |
| 循环 | `LoopCount=2` 跑两遍才收工 | 通过：`LoopIndex=2` |
| 缺段 | 缺段必须报 `segment-missing:<index>` | 通过：中间缺第 1 段、删掉末尾一段（声明段数 2）都报 `segment-missing:1` |
| 循环队列 | 按顺序取段、末尾回卷 0、空队列报错 | 通过：取 5 次得 `seg-0,seg-1,seg-0,seg-1,seg-0` |
| 台账往返 | Save → Load 逐字段相等；重启后 Save 字节一致 | 通过：2686 字节，4 条记录 / 4 条路线，两次保存逐字节相同 |
| 覆盖率几何 | 35m / 100m 的覆盖格数符合 πr²/格面积（±10%） | 通过：步行 **156** 格（预期 153.9，+1.4%）、骑行 **1264** 格（预期 1256.6，+0.6%）、比值 **8.10**（预期 8.16） |
| 集合关系 | 同位置骑行覆盖 ⊇ 步行覆盖 | 通过：156 ⊂ 1264 |
| 04:00 切日 | 03:59:59 与 04:00:00 的 `DayKeyAt` 不同；跨日清空、同日不清空、幂等 | 通过：`2025-03-08` / `2025-03-09`；次日 02:00 仍不清空 |
| 撤销 | 标记 N 次后撤销恢复覆盖率；撤销对「重置」生效 | 通过：3 次标记 468 格 → 撤 2 次回到 156 格；撤销重置后 156 格与归属日期一起回来 |
| 状态往返 | Load 后覆盖率与撤销栈都在，读回后撤销仍生效 | 通过：5124 字节；栈深 2（标记 + 重置），读回后 Undo 恢复 156 格 |
| 真机 | 覆盖率与真实跑图轨迹的吻合度、每日 04:00 与游戏内刷新是否同拍 | **未验证**：本环境没有游戏客户端 |
