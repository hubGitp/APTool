# 1-9 运行态 SQLite 迁移（计划）

> 级别：L3（换数据落地形态、动一条不变式、带发布门禁）
> 对应方案快照：`.pi/plan/1-9-运行态-sqlite-迁移方案-含项目现状分析与下一步取舍-20261209-2258.md`
> 状态：A→B→C→D 四步已实现，门禁见 §6 与「落地记录」。

## 1. 背景

**进度**：Phase 0 全关（0-1…0-8）；1-1 场景识别、1-2 帧中断与前台恢复、1-3 一条龙与检查点续跑、1-4 自动拾取、1-5 剧情跳过全部关闭；M2 收口批（静止画面确认心跳 + 锚点级阈值）已合并。

**P1 剩下四项卡在哪**

| 项 | 状态 | 卡点 |
| --- | --- | --- |
| 1-6 登录/领奖/邮件/商城 | 未开工 | 需要真机 UI 点位与控制模板，合成模板只能 fail-closed（1-4/1-5 已证明这条路走不通） |
| 1-7 传送 | 未开工 | 同上，需真机地图 UI 锚点 |
| 1-8 定位器 C# 化 | 未开工 | Python 基线随资产清理移出，A/B 对照已改为"自采标注"，仍要真机帧 |
| 1-9 SQLite 运行态 | 本批关闭 | 纯工程，无真机依赖 |

**存储层原有形态**（`src/XingYuan.Core/Storage/RunStore.cs`）
- `IRunStore` 只有 4 个成员：`RunStarted / Step / RunFinished / LoadCheckpoints`；`TelemetryRunStore` 只装饰这一层。
- 具体类型 `JsonlRunStore` 额外承担 `SetStrictFsync / TryLoadLedger / RecentRuns / RebuildFromDisk`，并被 `TaskLauncher / StateSnapshot / LaunchStep / WorkerHost` 以具体类型引用——这是本次迁移唯一的接线成本。
- 三条硬上限：`MaxLedgerLines = 200_000`、`MaxLedgerBytes = 8MB`（超限即 `ledger-too-large` → 判不可续）、`RebuildFromDisk` 最多回放 50 个文件。
- 崩溃语义：每 32 行 fsync、`run.end` 强制 fsync、`SetStrictFsync` 逐条 fsync；无 `run.end` 一律视为"中断且可续"。

**为什么做 1-9 而不是 1-6/1-7/1-8**：那三项的验收主体都在真机上（点位、模板、标注帧），现在开工只能产出更多 fail-closed 的不可验证代码。1-9 直接解掉两个可量化的天花板：8 小时挂机 + 一条龙放大 run 数之后的台账上限，以及"诊断时间线只有内存环 300 条 ≈ 2.5 分钟"。

**M2 遗留三条**（本批不修，需先进"拆帧源专项"）：低帧率下心跳粒度退化；中断开闸只认真帧；点击后确认没有独立超时兜底。

## 2. 要解决什么（外部可见变化）

1. 台账不再有 200k 行 / 8MB 上限：超长运行仍可续，不再出现 `ledger-too-large` 判死。
2. 强制杀进程后重启仍可续（`HasEnd=false` → `interrupted` → 可续），语义不变，但事实来源从"回读 JSONL"变成"读 WAL 已提交事务"。
3. 启动回放从"扫 50 个文件"变成"开库 + 完整性检查 + 统计"，日志仍打一行 `run store: … rebuilt runs=… in …ms`。
4. `--store=jsonl` 一键回退；旧 `runs/*.jsonl` 一次性导入且不删除。
5. 打包产物里 SQLite 原生库存在且可跑（发布脚本门禁覆盖）。
6. `QueryState` 多三个字段：`runStore`（`sqlite`/`jsonl`）、`runStorePath`、`storageFallback`（降级原因，正常为空）。

## 3. 方案

### 3.1 组 A：存储契约（先分离，再换实现）
- 新增 `IRunLedgerStore : IRunStore`，成员 `Info / SetStrictFsync / TryLoadLedger / RecentRuns / RebuildFromDisk`；`JsonlRunStore` 与新 `SqliteRunStore` 均实现之，`TelemetryRunStore` 留在 `IRunStore` 层不变。
- `TaskLauncher / StateSnapshot / LaunchStep / WorkerHost` 四处参数类型换成 `IRunLedgerStore`（无行为变化，可独立提交）。
- JSONL 的 `TryReadEvents / BuildLedger` 抽成 `JsonlLedgerReader`（公开静态类，供导入与测试复用），`RunStore.cs` 只剩接口 + JSONL 实现。

### 3.2 组 B：`SqliteRunStore`（新文件 `src/XingYuan.Core/Storage/SqliteRunStore.cs`）
- 库文件 `<data>/runs.db`，与 `runs/` 并列；JSONL 目录原样保留（只读，作回退与审计）。
- 单连接 + 复用自己的锁串行化；`journal_mode=WAL`、`synchronous=NORMAL`，`run.end` 与 `SetStrictFsync` 提升为 `FULL`（对齐原来"32 行批量 / strict 逐条 / 收尾必 fsync"三档）。
- 表：`runs`、`steps`（主键 `(run_id, step_id)` + `INDEX steps_at`）、`events`（追加表，本批只写不消费，给 0-7 P2-4 的诊断时间线留事实）、`meta`（`schema_version=1`、`jsonl_imported_at`）。
- 语义逐条对齐：无 `run.end` → `HasEnd=false` + `Reason="interrupted"`；同 `step_id` UPSERT 以最后一条为准；`DoneSteps` = distinct `Succeeded`；`RecentRuns` 过滤零步、按开始时间倒序；`TryLoadLedger` 只保留 `not-found` / `ledger-unreadable` 两个 reason（**没有 `ledger-too-large`**）。
- 完整性：开库先 `PRAGMA quick_check`；失败则把 `runs.db`（含 `-wal`/`-shm`）改名 `runs.db.corrupt-<yyyyMMddHHmmss>`、WARN、`storageFallback` 置原因并自动切回 JSONL——不静默、不删库。原生库缺失同样降级但**不改名**（库本身没事）。
- 时间字段统一 ISO-8601 带偏移，避免 `at` 排序漂移。

### 3.3 组 C：一次性导入与开关
- `--store=sqlite|jsonl`，默认 `sqlite`；认不出的值告警并回落默认，不报错退出。
- 库为空且 `runs/*.jsonl` 存在 → **按每秒预算分批**导入（复用 `JsonlLedgerReader`），`INSERT OR IGNORE` 保证幂等；每批导出完成后写 `meta(jsonl_import_cursor)`，整目录导完才写 `meta(jsonl_imported_at)`。JSONL 文件不动、不删；游标之外的文件一份都不许丢。
- `RebuildFromDisk` 在 SQLite 下 = 开库 + `quick_check` + 统计（`Files=1`），`RebuildReport` 语义与 `Slow` 判据不变。

### 3.4 组 D：测试与门禁资产
- 新增 `tests/XingYuan.Tests.Smoke/RunStoreAssertions.cs`：同一批断言用工厂对 JSONL 与 SQLite 各跑一遍（落盘计数、同 step 重试只剩最后一条、无 `run.end` 判 interrupted、`RecentRuns` 过滤与排序、5000 步不受上限、强杀可恢复、导入幂等、strict 可读回、单步耗时均值 < 5ms）。
- 新增集成场景 `store.sqlite`（`tests/XingYuan.Tests.Smoke/StoreScenario.cs`）：起 `capture.longrun` 造一次失败收尾 → 断言 `runStore=sqlite`、库文件存在、不再写 JSONL → 续跑跳过已完成步 → 直开库核对 3 条 `skipped` 与 `run.end`。
- 打包门禁：`scripts/publish-selfcontained.ps1` 的 `$checks` 增加 `worker\e_sqlite3.dll`；`Microsoft.Data.Sqlite` 版本固定（不浮动）；发布后对包内 Worker 跑一次 `store.sqlite`。

### 3.5 文档
- 本文件 + `docs/评审-1-9-SQLite运行态.md`。
- README 不变式 17 改写为"运行态以持久化存储为准"，新增一条"库损坏必须降级并留痕"；场景数 19→20、断言数同步。
- 《技术路线与功能规划》§7 / §10 / §11 与 `docs/功能清单.csv` 对齐。

## 4. 安全边界

- 不改采集、输入、视觉、任务调度任何行为；不动 App 界面。
- "宁可不续，不可少跑"保留：读不全就明确 `ledger-unreadable`，绝不返回部分步骤。
- 任何降级都必须：日志留痕 + 状态位可见（`storageFallback`）+ 自动回退，禁止静默重置台账。
- 不删除用户已有 `runs/*.jsonl`；不迁移、不覆写其他数据目录。

## 5. 文件级改动清单

| 文件 | 行数 | 改动 |
| --- | --- | --- |
| `src/XingYuan.Core/Storage/RunStore.cs` | 434 | 加 `IRunLedgerStore` / `RunStoreInfo` / `RunLedgerKinds`；JSONL 读写拆出到独立文件 |
| `src/XingYuan.Core/Storage/JsonlLedgerReader.cs` | 155 | 新增：JSONL 解析与 `BuildLedger`，供回退与导入共用 |
| `src/XingYuan.Core/Storage/SqliteRunStore.cs` | 448 | 新增：WAL 读写路径（连接、事务、`RecentRuns`、导入、读失败降级） |
| `src/XingYuan.Core/Storage/SqliteRunStore.Open.cs` | 191 | 新增：建表语句 + 开库完整性/版本门槛（partial 拆出，见评审 §3 的「文件膨胀」处置） |
| `src/XingYuan.Core/Storage/RunLedgerStores.cs` | 225 | 新增：开关解析、分批导入、降级与改名留证 |
| `src/XingYuan.Core/XingYuan.Core.csproj` | 13 | 固定 `Microsoft.Data.Sqlite` 版本 |
| `src/XingYuan.Worker/WorkerHost.cs` | 406 | 走工厂开库、打存储自述日志 |
| `src/XingYuan.Worker/Program.cs` | 162 | 解析 `--store` |
| `src/XingYuan.Worker/TaskLauncher.cs` / `LaunchStep.cs` / `StateSnapshot.cs` | 394 / 81 / 92 | 参数类型换接口；`QueryState` 增 3 字段；任务被拒时显式放开 strict 档位 |
| `src/XingYuan.Worker/CaptureController.cs` | 327 | 门禁中发现的既有缺陷：`∞`（从未有帧）改为 JSON `null`，见评审 §4 |
| `tests/XingYuan.Tests.Smoke/RunStoreAssertions.cs` | 479 | 双实现语义断言（落盘/去重/中断/strict/性能） |
| `tests/XingYuan.Tests.Smoke/RunStoreFallbackAssertions.cs` | 368 | 降级、结构门槛、分批导入、单写者门禁（从上一份拆出，避免单文件破 500 行） |
| `tests/XingYuan.Tests.Smoke/RunLedgerProbe.cs` | 259 | 新增：与存储无关的台账探针（场景不再只认 `runs/*.jsonl`） |
| `tests/XingYuan.Tests.Smoke/StoreScenario.cs` | 102 | 新增：`store.sqlite` 场景 |
| `tests/XingYuan.Tests.Smoke/Program.cs` | 2150 | 只加 6 行（表头 + 调用 + 场景分发 + 子模式分支），新逻辑不落在宿主里 |
| `tests/XingYuan.Tests.Smoke/ChainScenarios.cs` / `PickupScenario.cs` / `DialogScenario.cs` | 220 / 132 / 169 | 台账读取改走探针（三份合计净减 115 行：删掉文件轮询与手写 JSON 解析）；`StartData` 供新场景复用 |
| `scripts/publish-selfcontained.ps1` | 95 | `$checks` 增加 `worker\e_sqlite3.dll`；App 侧（`worker\` 之外）递归剥离 `e_sqlite3.dll` 并断言不存在 |

> 行数口径：`[System.IO.File]::ReadAllLines(<path>).Length`（`Get-Content \| Measure` 会漏空行，别用）。

## 6. 分层验证

| 层级 | 命令 | 预期 |
| --- | --- | --- |
| 构建 | `dotnet build XingYuan.slnx -c Release` | 0 error / 0 warning |
| 单元断言 | `XingYuan.Tests.Smoke.exe`（无参） | `ALL PASSED`，第四轮后 **439 项 / 第 22 组 59 条**（修复轮 410 → 第三轮 434 → 本轮 +5） |
| 视觉回归 | `--eval-scenes D:\Download\_gray --anchors=data/scenes/anchors.json` | 仍 43/43（存储不该影响识别） |
| 续跑 | `--pipe <name> --scenario=store.sqlite` | 中断 run 在续跑列表、续跑跳过已完成步、SQLite 下不写 JSONL |
| 打包 | `powershell -File scripts\publish-selfcontained.ps1` | `$checks` 全过、包内有 `e_sqlite3.dll`、包内跑通 `store.sqlite` |
| 断电 | 任务等待中断时 `taskkill /F` → 重启 | `HasEnd=false` + `interrupted`，步骤可完整读回 |

控频红线：Core/Storage 改动期间只跑"构建 + 无参断言"；集成场景与打包仅在批次收口跑一次。

## 7. 分批与提交

1. `feat(1-9): 运行态存储契约 IRunLedgerStore（Jsonl/Sqlite 双实现接缝）` — 组 A，纯重构。
2. `feat(1-9): SqliteRunStore（WAL + strict 提交 + 完整性降级）` — 组 B + 断言。
3. `feat(1-9): JSONL→SQLite 导入与 --store 回退开关` — 组 C + 导入幂等断言。
4. `test(1-9): store.sqlite 场景 + 打包原生库门禁 + 文档对齐` — 组 D 尾 + 本节文档。

## 8. 风险与回退

| 风险 | 处理 |
| --- | --- |
| 原生库不进发布包（首写就崩） | 发布脚本 `$checks` + 包内实跑 `store.sqlite`；失败即 `--store=jsonl` 回退 |
| WAL 掉电丢最近事务 | `run.end` / strict 用 `FULL`；启动 `quick_check`；损坏即改名留证 + 降级 |
| 库被并发占用 | 沿用 Worker 单实例 Mutex；打开失败 → `ledger-unreadable` + 降级 JSONL |
| 语义漂移（重试步骤、零步过滤） | 双实现跑同一批断言，任何一条不许分叉 |
| 文件膨胀 | `RunStore.cs` 只加接口；新实现独立文件；断言进新文件，不进 `Program.cs` |
| 首次 restore 需联网 | 版本固定，restore 一次后随包锁定 |

## 9. 本期不做

- 1-6 / 1-7 / 1-8（需真机点位、模板、标注帧）。
- M2 遗留三条判据（低帧率心跳锯齿、开闸只认真帧、点击确认超时兜底）——与"拆帧源专项"合并成下一批。
- 拆帧源专项本身、`MainWindow.xaml.cs` / `Program.cs` 拆分。
- 诊断时间线改查 DB（0-7 P2-4 收口）：本批只把 `events` 表写入备好，不消费。

## 落地记录（提交后补）

见 `docs/评审-1-9-SQLite运行态.md` 的「门禁实跑结果」与「偏差」。四处偏差摘要：

1. `SqliteRunStore.cs` 448 行 + `SqliteRunStore.Open.cs` 191 行（第四轮按「表结构/开库」与「读写路径」拆开，两半都在 500 行以内，见评审 §3）。
2. 强杀可恢复断言对两种实现都用 strict 模式：非 strict 的 JSONL 允许丢最近 ≤31 行缓冲，属既有语义，不是本批回归。
3. 门禁中发现并修掉一个**既有缺陷**（非本批引入）：采集未起时 `frameConfirmAgeMs = +∞` 会让 `QueryState` 整条回包序列化失败、连接被关。
4. 第四轮把「开库是否全扫 `quick_check`」改回**无条件全扫**：原判据（看 WAL 是否残留）在生产上恒为真（App 关窗口是 Kill Worker），既没省下开销，又让「WAL 被外部清掉 + 页损坏」的库溜进写路径。

## 10. 下一步（1-9 收口后）

1. **App 侧消费降级信号**（评审 §5 E2）：`StateSnapshot` 已经认真写了 `runStore` / `runStorePath` / `storageFallback`，但 App 一个都没渲染；库损坏自动回退 JSONL 时用户界面毫无提示。要做的是状态区挂一条常驻黄条（含 `runStorePath`），并把摘要写进 `ExportDiagnostics`。本批计划明写不动 App，故留下一批。
2. **诊断时间线改查 DB**：`events` 表只写不读（评审 §5 P1-1），内存环仍是唯一可看的时间线。
3. **Worker 加 `--data`**：集成场景与探针现在直接读写用户正式库 `%LOCALAPPDATA%\XingYuan\worker\runs.db`，sqlite 化之后“测试写正式库”的后果比“多几个 jsonl”重。加一个数据目录覆盖开关，场景改跑临时目录。
4. **库体量治理**：无 VACUUM / 裁剪策略（评审 §5 P2-1）；`Step()` 每步写 1 行 `steps` + 1 行 `events`（写放大 2 倍），8h 挂机放量后需要一条按时间或体积的裁剪规则。它与 M1 的启动 `quick_check`（无条件全扫）成本同源——两条必须一起排期，只做其中一条，另一条的代价会随库体量继续涨。
5. **单连接单锁**：App 若将来直接读库，会与 Worker 的单连接模型冲突（评审 §5 P2-2，读侧要么加只读连接池，要么统一走管道）。
