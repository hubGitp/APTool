# 评审 P2-E：采集/挖矿/砍树与战斗模板（2-6 + 2-7）

> 范围：`src/XingYuan.Core/Tasks/GatherJob.cs`、`src/XingYuan.Core/Combat/*`、`src/XingYuan.Worker/Modules/{GatherModule,CombatModule}.cs`、
> `tests/XingYuan.Tests.Smoke/{GatherAssertions,CombatAssertions}.cs`、`WorkerHost` 注册表两行、冒烟 csproj 的源码引入。
> 方法：`dotnet build XingYuan.slnx -c Release` + 冒烟断言实跑，不是纸面推演。
> 结论：**2-6 完成、2-7 完成**（真机项未验证）。构建 0 警告 0 错误，冒烟 **787 项断言全过**（本批新增 119 项：采集 68 + 战斗 51）。

## 1. 这批判定

| 项 | 上一版状态 | 本次 | 依据 |
| --- | --- | --- | --- |
| 2-6 采集/挖矿/砍树 | 只有拾取（1-4）与交互行 | 已完成 | 三种活动共用一条环：交互行选择、作业进度、产出确认、5 类失败原因全部有断言 |
| 2-7 战斗模板 | 无 | 已完成 | 三槽轮换、技能就绪、破韧 F、血量换人、离线决策表全绿；确定性有断言 |
| 采集半径口径 | — | 与 2-8 同源 | `GatherRadius` 直接读 `CoverageOptions.WalkingRadius/RidingRadius`，只有一处数字 |

## 2. 开发中自查出来并修掉的问题

| 编号 | 位置 | 问题 | 为什么必须修 | 修法 |
| --- | --- | --- | --- | --- |
| E-1 | `GatherJob.Result` | 进度计数（`_progressChanges++`）写在“组装返回对象”里 | 输出组装带副作用，进度计数会随调用次数漂移，日志里的“进度在走”就不作数了 | 计数移进 `Tick`：只有进度窗指纹真的变了才 +1，断言实测 200ms 处 `progress>=1` |
| E-2 | `GatherJob.AfterInteract` | 空场景判据写成 `candidates.Count == 0` | 扫描对条带每一行都会给“最高分模板”（纯黑画面每行 0 分）——该条件**永远为假**，空场景会跑去等满 1.5s 确认窗口，理由记成 `waiting-confirm` 而不是 `confirm-failed` | 改成 `AnyEvidence`（有没有过阈值的行）；断言从 `waiting-confirm` 变成 `confirm-failed`，与 1-4 口径一致 |
| E-3 | `GatherTarget` | 目标点自带 `TemplateId`，与 `GatherOptions.TemplateId` 两处口径 | 两处指不同模板时，扫描的行和日志里的活动名会对不上，排错方向全错 | 删掉 `GatherTarget.TemplateId`：屏幕上是哪一行只由活动决定 |
| E-4 | `GatherRadius` | 半径 35/100 在采集里又写了一份常量 | 2-8 的 `CoverageOptions` 已经有同一组数字，两份数字日后必然分叉（“覆盖率算得进去、采集说太远”） | 改为直接引用 `CoverageOptions.WalkingRadius/RidingRadius` + `Radius(CoverageMode)`，断言钉住同源 |
| E-5 | `CombatOptions` | `IdleLogEvery` 是没人读的配置项 | 配置项存在但没人读 = 假承诺，日后有人调它会以为生效 | 删除 |
| E-6 | `CombatSnapshot` | 把 `break` 当必填 | 大世界很多敌人没有破韧条，必填会把“没有破韧条”变成解析失败 | 改成可选（缺省 0），并加断言：没写 `break` 时按“没有破韧条”处理（落 `all-on-cooldown`） |
| E-7 | `GatherAssertions` | 断言里用 `using var frame = fx.Frame(...)` | `FrameBuffer` 不实现 `IDisposable`，直接编译失败（18 处） | 改普通局部变量；帧生命周期归 `FramePool` |
| E-8 | `GatherAssertions` | 初版用反射拿 `internal` 的 `GatherArgs.Parse` 来验参数解析 | 反射在 AOT/裁剪下有风险，而且模块已按源码编进冒烟工程，同程序集直接可访问 | 改成直接调用 `GatherArgs.Parse` |

## 3. 实测数字

| 指标 | 数值 | 备注 |
| --- | --- | --- |
| 采集断言 | **68 条 ok / 0 FAIL** | 12 个用例组：半径、活动、注册表、正常流程、5 类失败、空场景、靠近意图、三活动 |
| 战斗断言 | **51 条 ok / 0 FAIL** | 9 个用例组：默认值、轮换、全冷却、破韧、换人、距离、确定性、状态快照、注册表 |
| 冒烟全量 | **787 条 ok，ALL PASSED** | 含 P2-A/P2-B/P2-C 既有断言 |
| 构建 | `XingYuan.slnx` 0 警告 0 错误 | Core / Worker / App / Smoke 四个工程 |
| 决策表确定性 | 6 种局面 × 100 次 + 换新表各 1 次 = **606 次比较，0 不一致** | 不含任何时钟/随机数 |
| 采集半径边界 | 步行 35.0m 可达 / 35.01m `out-of-range`；骑行 100.0m 可达 / 100.01m 拒 | 等于半径算可达 |
| 战斗距离边界 | 20.0m 可打 / 20.01m `out-of-range`；NaN、∞ 同样归 `out-of-range` | 距离读不出时不许当贴脸打 |
| 换人阈值边界 | 0.29 换人 / 恰好 0.30 不换 / 阈值可配到 50%（45% 换、50% 不换） | `<` 口径被断言钉住 |
| 破韧边界 | 1.0 → 按 F；0.999 → 不按 F（改打技能）；不满 + 全冷却 → `break-unavailable` | “有破韧条但没满”与“没有破韧条”分开报 |
| 采集成功计数 | 正常流程 `interacts=1 confirmed=1 unconfirmed=0` | 一次采集只按一次交互 |

## 4. 边界确认

- **不改既有行为**：Core 只新增文件（`PickupRunner` / `DialogRunner` / `RouteExecutor` 一行没动），Worker 只在注册表加两行 `Add()`；既有断言全绿。
- **不空转报成功**：没有点位报 `target-missing`、没有状态源报 `state-unconfigured`、没有坐标报 `position-unavailable`、没有产出报 `confirm-failed`。四种“看不见”都变成明确失败。
- **不发不该发的输入**：采集只在“到位且有交互行”这一帧点一次交互行中心；战斗模块**一次输入都不发**（决策只进台账）。`ProtoInput` 断言链证明了建图路径不碰输入后端。
- **失败原因就是协议**：`target-missing` / `out-of-range` / `interaction-missing` / `progress-timeout` / `confirm-failed` / `enemy-missing` / `all-on-cooldown` / `low-hp-swap` / `break-unavailable`——字面量有断言，改名等于改协议。
- **发布边界**：新增代码只依赖 `System.Text.Json` 与 Core 自身，无反射、无动态加载，AOT 单文件发布不受影响。
- **测试不改生产**：冒烟只在 `%TEMP%\xingyuan-p2e-*` 下写日志/台账；不写 `data/`。

## 5. 未验证（真机项，不得当成已完成）

| 项 | 为什么现在验不了 | 交给谁 |
| --- | --- | --- |
| **单点采集确认率 100%** | 本环境没有游戏客户端，`gather.herb/ore/wood` 与 `loot.*` 都是合成模板 | 用户补真机模板后，单点采集连做 10 次，记录 `confirmed / (confirmed+unconfirmed)` |
| **20 场普通战斗零死亡** | 血量/破韧/距离读数未接（1-8 定位器 + 战斗状态识别都没做），本批只到决策表 | 真机状态源到位后按 20 场记死亡数 |
| 真机交互条带（行高 36 / 位置 1520,300） | 合成帧按 `InteractionBand.Default` 生成，真机列表可能更窄或行高不同 | 截图后改 `band` 参数并重跑 |
| `ConfirmSettleMs=50ms` 是否够 | 依赖真机 DWM 帧延迟，合成帧是“帧一来就对”的理想情况 | 真机采集时统计“点完到画面变化”的帧龄 |
| `progressTimeoutMs=8000` 是否合理 | 不同采集物作业时长未知 | 真机实测每种物件的作业时长 |
| 进度窗 ROI（760,986,400×24） | 占位值：真机进度条位置未采集 | 截图后标定并进参数 |
| 采集点世界坐标来源 | 地图点位与定位器都没接；模块现在只会报 `position-unavailable` | P2-1 数据 + 1-8 定位器 |
| 决策表单次耗时 | 未单独立门禁（纯函数、无 I/O；本批不拿猜测量级当结论） | 后续与真机发键层一起加计时断言 |

## 6. 后续与遗留风险

1. **半径口径耦合**：`GatherRadius` 直接引用 2-8 的 `CoverageOptions`。P2-C 若被回滚，采集会编译失败——这是刻意的（宁可编译失败，也不要两份数字悄悄分叉）。
2. **源码引入模块**：冒烟工程与 Worker 的 TFM 不同，模块按源码编入冒烟。代价是模块只能用 Core API——一旦有人在模块里引用 Worker 专有类型，冒烟工程会先编译失败。
3. **并发跑冒烟会互踩临时目录**：两份冒烟同时跑时，`jsonl` 台账断言出现过 3 条失败（串行跑全绿），与 2-6/2-7 无关，但排障时要先想到这一条。
4. **战斗模板还不能自己打**：本批交付“按什么键、为什么”，发键层与真机状态源都在后面；`combat.template` 现在接一次 JSON 快照就结束（`maxDurationMs` 到点收工）。
5. **采集单点单次**：一次任务只采一个指派点，多采集点的选点/排队在 P2-C 的段台账与后续批处理里做。
