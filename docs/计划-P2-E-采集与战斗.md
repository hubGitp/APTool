# 计划 P2-E：采集/挖矿/砍树与战斗模板（2-6 + 2-7）

> 级别：L2（两个业务任务模块 + 两块纯判据，不引入新依赖）。
> 上游见 [计划-P2-能自动跑图.md](计划-P2-能自动跑图.md)（§二/§三/§四/§五），前置批次 [P2-A](计划-P2-A-地图与导航数据.md)、[P2-B](计划-P2-B-路线执行器.md)。
> 状态：已实现，冒烟新增 **119 项断言全绿**（采集 68 + 战斗 51）。真机项（单点采集确认率、20 场战斗零死亡）**未验证**，见评审。

## 1. 要解决什么

P2-B 之后机器会自己走到点位了，但到了点位之后的事没人管：屏幕上那条交互列表里哪一行是本活动要按的、按下去了有没有在干活、干完有没有真的进包、进不去是为什么。战斗同理：三槽技能什么时候按、破韧条满了要不要先 F、血掉到多少该换人——这些以前是一条都没写过的判断。

做完之后外部表现：

- 采集/挖矿/砍树共用一条流程，只有「屏幕上那一行长什么样」不同：找交互行 → 走到点位（只发意图）→ 按交互 → 读作业进度 → 产出确认；
- **没产出就是没成功**：交互行消失但没见到掉落、或者整屏空掉，一律记 Unconfirmed（`confirm-failed`），绝不把“没看见”当成“成功”；
- 到不了的点当场报 `out-of-range`，不会一边走一边磨到超时；
- 战斗只产出「本帧按什么键、为什么」：三槽按就绪时间轮转、破韧满按 F、血量低于阈值换人、全冷却不空按；**不发任何输入**（本批交付决策表，发键层另说）。

## 2. 改动范围

新增文件：

| 文件 | 职责 |
| --- | --- |
| `src/XingYuan.Core/Tasks/GatherJob.cs` | 采集环状态机（`GatherActivity` / `GatherOptions` / `GatherTarget` / `GatherTick` / `GatherJob`）+ 理由字面量 `GatherReasons` + 半径入口 `GatherRadius` |
| `src/XingYuan.Core/Combat/CombatDecisionTable.cs` | 战斗决策表（`CombatInput` / `CombatDecision` / `CombatSlot` / `CombatOptions` / `CombatReasons`） |
| `src/XingYuan.Core/Combat/CombatSnapshot.cs` | 战斗状态快照（JSON）→ `CombatInput`，供真机状态源到位前先跑通链路 |
| `src/XingYuan.Worker/Modules/GatherModule.cs` | 任务 `gather.job`：读参数 → 喂帧与坐标 → 落日志/台账；移动只发意图 |
| `src/XingYuan.Worker/Modules/CombatModule.cs` | 任务 `combat.template`：取状态 → 喂决策表 → 落台账；不注入任何输入 |
| `tests/XingYuan.Tests.Smoke/GatherAssertions.cs` | 第 31 组断言（68 条） |
| `tests/XingYuan.Tests.Smoke/CombatAssertions.cs` | 第 32 组断言（51 条） |

改动的既有文件：

| 文件 | 改动 |
| --- | --- |
| `src/XingYuan.Worker/WorkerHost.cs` | 注册表加两行 `Add()`（`gather.job` / `combat.template`），常驻，不需要 `--selftest on` |
| `tests/XingYuan.Tests.Smoke/XingYuan.Tests.Smoke.csproj` | 以源码方式把两个 Worker 模块编进冒烟工程（Smoke 是 `net10.0`，Worker 是 `net10.0-windows10.0.19041.0`，不能引工程；复制一份模块才是真风险） |

**复用，不重写**：`Vision.InteractTemplateSet` / `InteractionCandidate.FrameCenter` / `InteractionBand`（交互行与坐标换算）、`PickupReasons`（`confirm-failed` / `loot-grew` 口径）、`Tasks.ITaskModule` + `TaskCatalog` + `TaskGraph`、`Exploration.CoverageMode` + `CoverageOptions`（35m / 100m 半径唯一来源）、`Vec2`。

**本期不做**：真实游戏内闭环（移动与发键都不在模块里）；OCR 读进度条（计划 §4 第 3 条）；多采集点排队与自动选点（点位由参数/数据指派，一次任务一个点）；战斗打断、走位、闪避、连招。

## 3. 采集流程（三种活动共用）

| 阶段 | 判据 | 结果 / 理由 |
| --- | --- | --- |
| 目标 | 参数里没有采集点 | `target-missing`（屏幕上有交互行也不猜它对应哪个点） |
| 可达 | 到点位距离 > 半径（步行 35m / 骑行 100m，含等于可达） | `out-of-range` |
| 靠近 | 距离 > 交互距离（默认 3m） | `Approach` + `ApproachTo`（只发意图，不碰输入） |
| 交互 | 到位置但条带里没有本活动的行（阈值 0.82） | `interaction-missing` |
| 交互 | 到位且有行 | `Interact`：点行中心，记下产出基线 |
| 作业进度 | 交互后一直拿着同一帧（进度窗指纹不变、掉落没变） | 超过 50ms 判定余量即 `confirm-failed`（交互没生效） |
| 作业进度 | 进度窗在变但作业走不完 | 超过 `progressTimeoutMs`（默认 8s）→ `progress-timeout` |
| 产出确认 | 掉落图标变多 | 成功（`loot-grew`） |
| 产出确认 | 交互行消失但整屏没有过阈值的行 | Unconfirmed（`confirm-failed`），不等窗口 |
| 产出确认 | 交互行消失、屏上还有别的行但没有掉落 | 等 `confirmTimeoutMs`（默认 1.5s）后 Unconfirmed（`confirm-failed`） |

作业进度按计划 §4 第 3 条**不做 OCR**：只认「进度窗（参考 1920×1080 的 `760,986,400×24`）像素指纹变化」+「交互行是否消失」两条证据。

## 4. 战斗决策表

输入：`NowSeconds` / `EnemyPresent` / `DistanceMeters` / `HpPercent` / `BreakGauge` / 三槽 `ReadyAtSeconds`。
输出：`CombatDecision(Action, Key, Slot, SwapCharacter, Reason)`。**不看时钟、不取随机数、不碰输入后端**。

| 优先级 | 条件 | 输出 | 理由 |
| --- | --- | --- | --- |
| 1 | 没有敌人 | 不按 | `enemy-missing` |
| 2 | 距离 > 20m（含 NaN / ∞） | 不按 | `out-of-range` |
| 3 | 血量 < 阈值（默认 0.30，恰好等于不换） | 换人 | `low-hp-swap` |
| 4 | 破韧条 = 满（默认 1.0） | 按 F | `break` |
| 5 | 有就绪技能槽 | 按 1/2/3（取最早就绪的，同刻取槽号小的） | `skill-ready` |
| 6 | 有破韧条但没满、技能全冷却 | 不按 | `break-unavailable` |
| 7 | 其余（全冷却、没有破韧条） | 不按 | `all-on-cooldown` |

顺序不是随便排的：破韧排在血量之前就会拿 F 顶掉血量保护；换人排在距离之前就会出现“隔着 40 米换人”。

## 5. 关键取舍

| 取舍 | 选项 | 结论与理由 |
| --- | --- | --- |
| 三种活动 | 各写一套环 | 一条环 + 三个模板 id：否则“进度超时”“产出没确认”迟早三份口径 |
| 移动 | 模块自己发方向键 | 只输出 `ApproachTo` 意图：移动归路线执行器（P2-B），采集模块不该有第二套控制律 |
| 产出确认 | 见到交互行消失就算成功 | 必须见到掉落变多才算成功：采集没进包 = 白跑，报成功比报失败危险 |
| 空场景 | 当作“还在读进度” | 当作 Unconfirmed：整屏都没有过阈值的行时不存“产出变多”的证据 |
| 半径数字 | 在采集里再写一份 35/100 | 直接引用 `CoverageOptions.WalkingRadius/RidingRadius`：覆盖率与采集必须是同一个数字 |
| 战斗状态来源 | 硬编/读内存 | 外部 JSON 快照（`CombatSnapshot`）：真机状态源（1-8 定位器 + 血量/破韧识别）还没接，先把链路跑通 |
| 战斗发键 | 模块直接发键 | 不发：本批交付决策表，「想按什么」进台账；发键层等真机状态源一起做 |
| 换人阈值边界 | `<` 还是 `<=` | `<`（恰好 30% 不换），断言把边界钉住 |

## 6. 验收

| 项 | 判据 | 本次结果 |
| --- | --- | --- |
| 注册表 | 两个模块能 `Add`、重复 id 报错、未注册 id 不兜底 | 通过 |
| JSON 建图 | `gather.job` / `combat.template` 按参数建出 `TaskGraph`，根是单节点序列，步超时来自参数 | 通过 |
| 采集正常流程 | 交互 → 行消失 + 掉落出现 → 成功 | 通过（`interacts=1 confirmed=1`） |
| 采集失败原因 | target-missing / out-of-range / interaction-missing / progress-timeout / confirm-failed 各自命中 | 通过 |
| 空场景口径 | 空场景 = Unconfirmed，且不算成功 | 通过 |
| 半径 | 步行 35.0m 可达 / 35.01m 拒；骑行 100.0m 可达 / 100.01m 拒 | 通过 |
| 三槽轮换 | 全就绪 → 1 槽；1 槽冷却 → 2 槽；全冷却 → `all-on-cooldown` 且不按键 | 通过 |
| 破韧 | 满 → F；0.999 → 不按 F（打技能）；不满 + 全冷却 → `break-unavailable` | 通过 |
| 换人 | 0.29 换人；恰好 0.30 不换；阈值可配 | 通过 |
| 距离 | 20.0m 可打 / 20.01m 拒 / NaN 与 ∞ 归到 out-of-range | 通过 |
| 确定性 | 同输入 6 种局面 × 100 次 + 换新表各算一次，0 不一致 | 通过 |
| 构建 | `dotnet build XingYuan.slnx -c Release` | 0 警告 0 错误 |
| 真机 | 单点采集确认率 100%、20 场普通战斗零死亡 | **未验证**（见评审 §5） |
