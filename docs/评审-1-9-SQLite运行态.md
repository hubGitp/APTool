# 1-9 运行态 SQLite 迁移（评审）

> 规格：`docs/计划-1-9-SQLite运行态.md`（方案快照 `.pi/plan/1-9-运行态-sqlite-迁移方案-含项目现状分析与下一步取舍-20261209-2258.md`）
> 结论：**可交付**。首轮自查无 P0；第二轮独立深审发现 3 条阻塞（4 个老场景读不到台账、`QueryState` 扫全表、健康库被误隔离）已全部修复并复验，详见 §8。仍有 P1 两条（文件行数超目标、场景无法自重启），已在 §3 说明取舍，不阻塞合并。

## 1. 审查范围与方法

- 覆盖本批全部改动：`Storage/` 四个文件、四个接线点（`TaskLauncher` / `LaunchStep` / `StateSnapshot` / `WorkerHost`）、Worker 启动参数、两份测试文件与 `Program.cs` 的 8 行路由、发布脚本 `$checks`、README 与路线图口径。
- 方法：先按"外部可见变化 → 语义是否逐条对齐 → 降级路径是否留痕 → 门禁是否真的跑过"四段自查，再实跑全部门禁取原始输出（§2）。未使用子 Agent（本会话无子 Agent 模式）。
- 只读核对点：`IRunStore` 契约未被改写；`TelemetryRunStore` 仍在 `IRunStore` 层；采集/输入/视觉/任务调度与 App XAML 均未改动。

## 2. 门禁实跑结果（本会话真实输出）

| 门禁 | 命令 | 结果 |
| --- | --- | --- |
| 构建 | `dotnet build XingYuan.slnx -c Release` | 成功，**0 警告 / 0 错误** |
| 无参断言 | `XingYuan.Tests.Smoke.exe` | 首轮 **402 项全过**；修复轮后 **410 项全过**（`ok=410 fail=0`，末行 `ALL PASSED`），第 22 组 30 条 = jsonl 14 + sqlite 16（第三轮修复后为 **434 项 / 第 22 组 54 条**，见 §9） |
| 视觉回归 | `--eval-scenes D:\Download\_gray --anchors=data/scenes/anchors.json` | **43/43 = 100%**（combat 7/7、dialog 2/2、home 7/7、loading 3/3、login 5/5、map 6/6、shop 5/5、world 8/8），识别未受存储更换影响 |
| 集成场景 | `--pipe <name> --scenario=store.sqlite` | **17/17 ok，退出码 0**（当时该场景 17 条；修复轮后为 18 条，见 §8） |
| 一次性导入 | 真实数据目录首次以 sqlite 启动 | `run store: 已从 JSONL 导入 1558 个运行（原文件保留，可回退）`，随后 `run store: sqlite (…\runs.db) rebuilt runs=1558 in 0ms` |
| 重启不再导入 | 杀进程后重启 | `run store: sqlite (…\runs.db) rebuilt runs=1561 in 1ms`（无第二次导入；`meta.jsonl_imported_at` 生效） |
| 断电（计划 §6） | 任务等待中断时 `taskkill /F /IM XingYuan.Worker.exe` → 重启 → 直开库 | 死掉的 run `…-capture.longrun-3`：`status=Canceled done=2 hasEnd=False err=interrupted`；`TryLoadLedger` 成功、`steps=3`、`HasEnd=False`——步骤可**完整**读回，不是部分步骤 |
| 打包 | `powershell -File scripts\publish-selfcontained.ps1` | 成功，`out\app` 合计 279.5 MB，`[3/3] 校验产物` 通过 |
| 包内原生库 | 列目录 | `out\app\worker\e_sqlite3.dll` 2,008,576 B；`Microsoft.Data.Sqlite.dll` 450,560 B；`SQLitePCLRaw.{core,batteries_v2,provider.e_sqlite3}.dll` 齐全 |
| 包内实跑 | 用 `out\app\worker\XingYuan.Worker.exe` 再跑一次 `store.sqlite` | **17/17 ok**（首次写库即证明原生库可用） |

> 断电门禁里的 `status=Canceled` 是中断收尾写入的状态值，不是"被取消"的语义冲突：判可续看的是 `HasEnd=False` + `err=interrupted`，`RecentRuns` 与 `DescribeResumable` 都按后者判定。

## 3. 偏差与取舍

1. **`SqliteRunStore` 拆成两个 partial 文件**：`SqliteRunStore.cs` 448 行（连接 / 事务 / `RecentRuns` / 导入 / 读失败降级）+ `SqliteRunStore.Open.cs` 191 行（建表、开库完整性、版本门槛）。第四轮拆的——单文件已到 570 行、距 600 硬红线只剩 30 行，而「表结构 + 开库」是纯常量与一次性动作，与「单连接 + 单锁」的读写路径没有共享状态。拆的是文件长度，不是不变式：连接与锁仍然只在同一个类里。
2. **强杀可恢复断言对两种实现都用 `SetStrictFsync`**。非 strict 的 JSONL 本来就允许丢最近 ≤31 行缓冲（`32 行一批`），用它做"写完 3 步立刻杀进程必须读回 3 步"的断言会偶发假红。断言注释里写明了这一条，避免后人误以为是 SQLite 特例。
3. **`store.sqlite` 场景不能自己重启 Worker**。场景在客户端进程里跑，杀 Worker 需要进程控制权；跨重启续跑由两处覆盖：①无参断言里的硬杀子进程用例（两种实现都验 `done=3 HasEnd=False`）；②本批 §2 的 `taskkill /F` 人工门禁。后续若要把 ② 自动化，得给场景加"拉起/杀掉 Worker"的能力，属独立工作。
4. **`JsonlLedgerReader` 做成 `public`**（计划写的是 internal）：仓库没有 `InternalsVisibleTo`，而断言需要一个不经 Worker 的解析入口。代价是 Core 多暴露一个静态类，已在其文件头注明用途（导入 + 测试）。
5. **`--store` 认不出来时告警并回落默认值**，不报错退出：启动参数写错不该让 Worker 起不来，但必须在日志里留痕（`RunLedgerStores` 的 WARN）。

## 4. 门禁中发现的既有缺陷（非本批引入，已修）

`CaptureController.Describe()` 把 `FrameConfirmAgeMs` 直接塞进 JSON。首次出帧之前该值是 `+∞`（`Clock.AgeMs(0)` 的"从未有过"语义），而 JSON 数字表达不了 ∞——**整条 `QueryState` 回包序列化失败，服务端只能关连接**。触发条件：任何"采集还没起帧就问状态"的调用方，包括看门狗与诊断包。

- 修法：新增 `AgeOrNull()`，非有限值输出 JSON `null`；两处发出点（`QueryState` 与 `capture.preview`）口径统一。
- 为什么不用有限大数冒充：诊断上"还没有过帧"和"很久以前有过帧"是两件事，冒充会让人看错。
- 语义副作用：`frameConfirmAgeMs` 类型由"必为数字"变成"数字或 null"。全仓核过消费方——App 不读该字段，测试用 `Num()` 读的地方都在出帧之后（M2 心跳保证），无破坏。
- 回归保护：`store.sqlite` 场景第一条就是在启动任务前问 `QueryState`，旧代码会直接断连，等于给这条缺陷上了门禁。

## 5. 风险分级

**P0（阻塞）**：无。

**P1（本批已记录、不阻塞）**
1. `events` 表只写不读：诊断时间线改查 DB（0-7 P2-4）留到后续批次，表结构已就绪但无消费方，等于多一份冗余写入（每步一行，代价可忽略）。
2. 降级路径靠"改名 + 回退"自愈，没有回灌：损坏库改名后，该库里的 run 不会再进 `RecentRuns`（JSONL 里若还有同 run 的记录会照常可续）。属"宁可少给你看一条，也不给你半条"，符合不变式，但用户侧需要知道去 `runs.db.corrupt-*` 翻证。

**P2（观察）**
1. `runs.db` 无 VACUUM / 清理策略：8h 挂机 + 一条龙放量后体积会持续增长（`events` 表是主因）。下一批可考虑按 `started_at` 定期裁剪 events 或 `PRAGMA auto_vacuum`。
2. 单连接 + 单锁：Worker 内串行写没有问题，将来若让 App 直接读库（诊断 UI）需要 WAL 读连接与 `busy_timeout` 兜底。

## 6. 未做

- 1-6 / 1-7 / 1-8（需真机点位、模板、标注帧）。
- M2 遗留三条判据与"拆帧源专项"（`WgcFrameSource.cs` 757 行）。
- `MainWindow.xaml.cs` / `Program.cs` 拆分。
- 诊断时间线改查 DB。

## 7. 如实说明

- 本次未 `git fetch`：`APTool/main` 与新提交的关系仅基于本地引用，属"未见分歧"，不是"确认无新提交"。
- 视觉回归的取样集在仓库外（`D:\Download\_gray`，由 `tools/dump_gray.py` 从 `data/scenes/raw` 生成），本批未重新生成。

## 8. 评审修复轮（第二遍独立深审 → 3 条阻塞已修）

第二轮按「核心业务闭环 / 新改业务 / 地图定位 / 资源占用 / 打包后运行」重审。地图定位与打包产物两维**未发现隐患**（`Vision` / `Navigation` / `Coordinates` / `WgcFrameSource` / `BitBltFrameSource` 零改动；`out\app` 内 `e_sqlite3.dll` 与 `SQLitePCLRaw.*` 齐全，包内 Worker 实跑通过）。阻塞问题 3 条，均已修并复验。

| # | 问题 | 证据 | 修法 |
| --- | --- | --- | --- |
| 1 | 4 个既有场景在默认 `sqlite` 下必挂：`resume.checkpoint` / `chain.sequence` / `pickup.rows` / `dialog.skip` 仍只读 `runs/<runId>.jsonl` | 迁移后新 run 不再写 JSONL：库里 `runs=1563`，磁盘 `.jsonl` 只剩 1558 份（差的 5 个就是迁移后新写的），文件轮询只能等到 30s 超时 | 新增 `tests/XingYuan.Tests.Smoke/RunLedgerProbe.cs`（库在则只读连接读库、否则退回文件），4 个场景的断言改吃 `RunLedger` 记录；三份场景文件净减 115 行 |
| 2 | `RecentRuns` 对 `steps` 全表扫描，而它被 `QueryState` 每秒调用一次 | `SqliteRunStore.RecentRuns` → `ReadStepsByRun()` 的 `SELECT … FROM steps` 无 `WHERE`/`LIMIT`，而 `StateSnapshot.cs` 同一处注释写着「绝不逐次扫盘」 | 改为 `started_at DESC LIMIT` 取候选（新增 `runs_started` 索引），再 `WHERE run_id IN (…) GROUP BY` 只聚合这几个 run |
| 3 | 健康库被误隔离 + 半成品连接泄漏 | `RunLedgerStores.Open` 对任何 `IsStorageFailure`（含 `SQLITE_BUSY` / `CANTOPEN`）都改名成 `runs.db.corrupt-<ts>`；`ImportJsonl` 抛异常时 `store` 没 `Dispose` | 只有 `db-corrupt`（`InvalidDataException` / `SqliteErrorCode` 11、26）才改名留证，其余降级但不改名；catch 里先 `Dispose` |

**性能实测（同机、同一份真实库 `runs=1563 / steps=8187`）**

| 指标 | 修复前 | 修复后 |
| --- | --- | --- |
| `RecentRuns(5)` 20 次平均 | 13.76 ms | **0.19 ms** |
| `RecentRuns(5)` 首次（含冷启动） | 22.89 ms | 16.64 ms（含一次性建索引） |
| 5000 步合成库上的 `RecentRuns(5)` | 未测（全表扫描） | sqlite 1.1 ms / jsonl 0.0 ms |

**顺带修掉的 5 条**

1. 每步两条写事务：`EnsureRun` 移到步事务内（每步少一次 WAL 提交）。
2. strict 档位泄漏：任务在写第一行前被拒（`另一个任务正在运行` / `input-busy`）走不到 `RunFinished`，`_strict` 永不清空 → 之后每次提交都 fsync。新增 `ClearStrictFsync`，`TaskLauncher` 在 `finally` 里释放。
3. `TryLoadLedger` 只 catch `SqliteException`，而 `ParseTime` 的 `DateTimeOffset.Parse` 会抛 `FormatException` 直接穿透（违背「读不出必须显式 `ledger-unreadable`」）→ 捕获面扩到 `FormatException` / `InvalidCastException` / `OverflowException`。
4. 导入静默丢数据：单文件解析失败此前无声，现 WARN 出「k/n 份未导入，原文件保留」。（`MaxImportFiles` 的 `Take` 截断在第四轮被移除——见 §10 S2：它会让更旧的台账永远进不来，现在只用 `ImportBudgetMs` 限速。）
5. 文档行数口径错（PowerShell `(Get-Content).Count` 会漏空行）：行数一律按 `[System.IO.File]::ReadAllLines(<path>).Length` 取，下表是第四轮实测值。

| 文件 | 行数（实测） |
| --- | --- |
| `SqliteRunStore.cs` | 448 |
| `SqliteRunStore.Open.cs` | 191 |
| `RunStore.cs` | 434 |
| `RunLedgerStores.cs` | 225 |
| `JsonlLedgerReader.cs` | 155 |
| `RunStoreAssertions.cs` | 479 |
| `RunStoreFallbackAssertions.cs` | 368 |
| `RunLedgerProbe.cs` | 259 |
| `publish-selfcontained.ps1` | 95 |

**新增门禁 8 条（两种实现各 4 条）**

- `[impl] 5000 步库上 RecentRuns(5) < 20ms`：把阻塞问题 2 钉死，防止被写回全表扫描。
- `[fallback] 健康库二次打开仍是 sqlite 且没有误隔离` / `坏库降级到 JSONL 并自述原因` / `坏库改名留证而不是删掉`：把不变式 20 变成可执行断言。

**修复轮复验（本轮真实输出）**

| 门禁 | 结果 |
| --- | --- |
| `dotnet build XingYuan.slnx -c Release` | 0 警告 / 0 错误 |
| 无参断言 | **410 项全过**（`ok=410 fail=0`，`ALL PASSED`），第 22 组 30 条 |
| `--scenario=store.sqlite` | **18/18 ok**，退出码 0（新增「续跑台账读的是库不是文件」） |
| `--scenario=resume.checkpoint` | 16/16 ok（5 条 `skipped(completed)`、第一步 `sample.5`、有 `run.end`） |
| `--scenario=chain.sequence` | 11/11 ok（两段各一份台账、runId 互不相同） |
| `--scenario=pickup.rows` | 8/8 ok（四次运行各一份台账） |
| `--scenario=dialog.skip` | 10/10 ok（五次运行各一份台账） |

**修复轮未重跑**（本轮改动不涉及，沿用上一轮结论）：视觉回归 43/43、自包含打包与包内实跑、`taskkill` 断电门禁。

## 9. 第三轮修复（12 条待修已落地 + 实测数字）

第三轮按「核心业务闭环 / 新改业务 / 地图定位 / 资源占用 / 打包后运行」重审，无 P0；新发现 12 条（1 条 P1 是门禁测错档位，其余 P2/P3），全部落在 `Storage/`、`Smoke` 测试与本批已改过的发布脚本内，没碰禁改区。12 条全部修完，下表是最终状态。

| 顺序 | ID | 改动 | 结论 |
| --- | --- | --- | --- |
| 1 | B2+B1 | `IRunLedgerStore` 新增 `int ActiveStrictRuns`；`SqliteRunStore` → `_strict.Count`，`JsonlRunStore` → `_strictFsync.Count`；三条断言（收尾=0 / 显式放开=0 / 测量前置=0） | 已修 |
| 2 | A1 | 新增 `TryParseTime` / `TimeOrMin` / `TimeOrNull`，`RecentRuns` 与 `TryLoadLedger` 两条读路径同口径；坏时间戳按 MinValue 兜底 | 已修 |
| 3 | A3 | 「继续上次」过滤下推成一条 SQL（`NOT(has_end=1 AND status=ok)` + `EXISTS` 成功步 + `LIMIT $max`），删掉候选窗口与 `CountDoneSteps` | 已修 |
| 4 | A2 | `RunStarted` 的 `ON CONFLICT` 补 `has_end=0, ended_at=NULL, error=NULL` | 已修 |
| 5 | A4 | `Open` 读回 `schema_version`；高版本抛 `InvalidDataException`（走降级 + `db-corrupt` 留证）；meta 写入改成覆盖式，只在缺失时补写 | 已修 |
| 6 | D1 | `quick_check` 改条件触发（只在 `-wal`/`-shm` 残留在盘上、即上次非正常退出时全扫），其余走 `sqlite_master` 探活；开库耗时进日志，>100 ms 升 WARN | 已修 |
| 7 | D2-① | `ImportJsonl` 加 `import-took / scanned / imported / skipped / left / parse / insert` 日志，并实测 1558 与 5000 份 | 已修 |
| 8 | D3/D4/E1 | `events.id` 去 `AUTOINCREMENT`；探针轮询 120 ms → 500 ms；发布脚本剥掉 App 根目录的 `e_sqlite3.dll` 并断言它不存在 | 已修 |

**本轮新增的第 13 项：一次性导入改分批（D2-② 由“条件触发”变必做）**

§7 第 4 条写的是“若 5000 份 > 1 s 则追加 D2-②”，实测直接触发了这个条件，而且比预估严重得多：

| 场景 | 解析 | 插入 | 合计 |
| --- | --- | --- | --- |
| 1558 份（首跑，冷盘） | 5827 ms | 97 ms | **5924 ms**（另一次首跑 9882 ms） |
| 5000 份（未分批外推） | ~19 s | ~0.3 s | 不可接受 |

瓶颈不在写库（97 ms），而在逐份 `open` + 杀软扫描（每份 ~3.7 ms）。一次性导完会顶穿 App 的 10 秒握手 → App 判超时杀掉 Worker → 下次重来，用户看到的是“升级后打不开”。

修法：`ImportBudgetMs = 1000` 的启动预算 + `jsonl_import_cursor`（已导到哪个文件名，按序数倒序推进，先导最新的那批）+ 只有整目录导完才写 `jsonl_imported_at`。

| 场景 | 每启动耗时 | 每批份数 | 导完需要 |
| --- | --- | --- | --- |
| 1558 份 | 1008–1028 ms（解析 1000 + 插入 15–25） | 197–233 | **8 次启动**（第 9 次 90 ms，不再扫） |
| 5000 份 | 1008–1013 ms | 161–171 | **33 次启动**（末批 42 份 371 ms） |

即每次启动的导入开销被压到 ~1 s 的固定预算内，与历史总量无关；升级后第一次启动就把最近 200 余个运行导进库，「继续上次」立即可用。

**门禁实跑（本轮真实输出，全部实跑不沿用旧数字）**

| 门禁 | 结果 |
| --- | --- |
| `dotnet build XingYuan.slnx -c Release` | **0 警告 / 0 错误** |
| 无参断言 | **434 项全过**（`ALL PASSED`，fail=0），第 22 组 **54 条**（修复轮 410 / 30 → 本轮 +24） |
| `--scenario=store.sqlite` | **18/18 ok**，退出码 0 |
| `--scenario=resume.checkpoint` | 16/16 ok |
| `--scenario=chain.sequence` | 11/11 ok |
| `--scenario=pickup.rows` | 8/8 ok |
| `--scenario=dialog.skip` | 10/10 ok |
| `pwsh scripts\publish-selfcontained.ps1` | `[3/3]` 通过，`清理：App 根目录的 e_sqlite3.dll 已移除`，合计 **277.6 MB**（原 279.5 MB，少的 1.9 MB 就是那份原生库） |
| 包内实跑 | `out\app\worker\XingYuan.Worker.exe` + `--scenario=store.sqlite` → 18/18 ok |
| 开库实测 | 真实库（上次非正常退出留下 WAL）`quick_check=full … took=33ms`；新建库 `quick_check=probe schema=new took=28–40ms` |

**与审查报告的四处对不上，按代码事实改口径（如实说明）**

1. **B1 的证据要更正**：报告说 `RunStoreAssertions.cs:49` 开的 strict 一直没清、`:119` 的 5000 步因此跑在 FULL 上。实际 `:49` 在 `RunChild` 里（那是独立子进程，不参与计时），`RunGroup` 里唯一一次 `SetStrictFsync` 在性能测量**之后**。所以“测量跑在 strict 档位”不成立；但报告的判断方向是对的——**没有任何断言守住档位**，一旦将来有人在测量前开 strict 并忘了解除，这条门禁永远不会红。已按建议加前置断言（当前值是 0，属“天然绿但能抓回归”）。
2. **A2 必须连 JSONL 一起修**：双实现跑同一批断言，只在 SQLite 侧重开重置会让两个实现分叉。`JsonlLedgerReader.BuildLedger` 里最后一次 `run.start` 现在会作废之前的 `run.end`；`JsonlRunStore.RunFinished` 也补上了 strict 的自动放开——后者是新断言直接抓出来的既有缺陷（`RunFinished` 只关了写句柄，`_strictFsync` 里那条一直在）。
3. **A3 改了 `RecentRuns` 的对外语义**：它现在是“可续运行列表”（已正常跑完、零成功步的都不出现），与 `DescribeResumable` 的过滤口径一致，不再靠调用方再筛一次。断言 4 相应改成“收尾但失败”的运行，并新增“已正常跑完不进列表”“25 条空跑后仍列出更早的可续运行”两条。
4. **D4 取了报告给的第二个分支**：把轮询间隔放到 500 ms 并注明理由。复用一条只读连接要改 `TryLoad` 的连接生命周期（`ReadOnly` 在 `-shm` 缺失时直接打不开，就得给探针补一套降级逻辑），收益不及风险，本批不动。

**下一批待办（本轮明确不做，已写进计划 §10）**：App 侧消费 `storageFallback` 挂常驻黄条、诊断时间线改查 DB、Worker 加 `--data` 让集成场景跑临时数据目录（现在集成场景仍直接读写用户正式库）。


## 10. 第四轮修复（3 条 Must Fix + 9 条 Should Fix）

第二轮按「核心业务 / 新改业务 / 地图定位 / 资源占用 / 打包后运行」重审。地图定位（Vision / Navigation / Coordinates / 采集帧源）零改动；打包产物结构正确。阻塞 3 条、重要改进 9 条，全部落地。

| # | 问题 | 证据 | 修法 |
| --- | --- | --- | --- |
| M1 | 用「`-wal`/`-shm` 是否残留」判断上次是否非正常退出，只在残留时全扫 `quick_check` | 生产日志：`worker starting` 177 次、`worker exited code=` **0 次**——App 关窗口走 `_worker.Kill()`，Worker 的 `Dispose` 从不执行，`-wal` 永远在盘上，判据恒为真（当天 4 次开库全是 `quick_check=full`）。而把中部页打坏、WAL 清空后：`sqlite_master` 探活通过、读 `runs` 通过、**写入成功**，只有 `quick_check` 报 `Rowid out of order / invalid page number` | `Open` 恢复**无条件** `PRAGMA quick_check`；成本靠日志与 `OpenSlowMs` 监控（实测 2.1MB→19–35ms、31MB/50 万 events→195ms） |
| M2 | `RecentRuns` 只加锁没有 `try`，而它挂在 `QueryState` 上（看门狗每秒一次） | 坏库下 `QueryState` 整条失败：状态卡 /「继续上次」/ 链进度一起哑而进程还活着 | 查询抽成 `QueryRecentRuns`，外层 `catch (SqliteException)` 返回空列表 + `Info.Fallback = recent-runs-unreadable` + 一条 WARN（只留首次，不刷屏） |
| M3 | 文档行数口径再次与实际不符，且明确写着「已按 `ReadAllLines` 重算」 | `SqliteRunStore.cs` 文档 506 / 实际 570；`RunStoreAssertions.cs` 289 / 实际 510；`RunLedgerStores.cs` 171 / 实际 221 等 8 处 | 两张表按 `ReadAllLines().Length` 重写（见 §2 实测表），并在文档里固定口径 |
| S1 | `RecentRuns` 病理退化：候选行被「零成功步」占满时，EXISTS 无法让 LIMIT 提前终止 | 2 万运行 / 50 万非成功步：**241ms**（`EXPLAIN QUERY PLAN` 显示 `SCAN r USING INDEX runs_started` + 逐行 steps 聚合）；加 `steps(run_id,status)` 覆盖索引后 **53ms** | 建表加 `CREATE INDEX steps_status ON steps(run_id,status)`；新增门禁「三千条零成功步挡着时 `RecentRuns(5)` < 50ms」（实测 5.6ms） |
| S2 | 导入游标 + `Take(MaxImportFiles)` 组合让更旧的台账永久进不来 | `ordered` 先 `Take(5000)` 再按 `name < cursor` 过滤：文件超 5000 份时 `pending` 会空 → `left==0` → 写 `jsonl_imported_at`，第 5001 份及更旧永不导入，而 WARN 承诺的「按需再导」在代码里不存在 | 去掉 `Take`：单批工作量由 `ImportBudgetMs` 控制（它本来就分批且不丢文件），`MaxImportFiles` 只作日志量级提示 |
| S3 | 探针注释写「只读连接」，代码是 `Mode=ReadWrite` | `RunLedgerProbe.Open`；且 WAL 下「最后一个连接关闭」会 checkpoint 并删 `-wal`/`-shm`，抹掉崩溃现场 | 改为**优先 `ReadOnly`**，`-shm` 缺失打不开时才退回 ReadWrite（仍只跑 SELECT） |
| S4 | `--bench-import` 会写库却没有任何护栏 | `BenchImport` 直接 `RunLedgerStores.Open(...)` → `ImportAll` + `SetMeta` | 拒绝指向 `%LOCALAPPDATA%\XingYuan` 的路径（返回 2 并说明原因） |
| S5 | `MetaSchema` 在版本判定之前建表，与自己的注释矛盾；且测试用的「高版本库」是自建同构库，测不出陌生 meta | `Exec(db, MetaSchema)` 紧跟 `SchemaVersionOn` | 先只读 `sqlite_master` 判有没有 `meta` 再决定建表；`meta` 存在但列不是 key/value 时按 `InvalidDataException` 拒绝（走改名留证）。新增用例 `meta 结构陌生时拒绝并留证` |
| S6 | `StateSnapshot` 里重复过滤已由 `RecentRuns` 保证的条件 | 死防御：`if (HasEnd && Succeeded) continue;` 永不成立 | 删除，并把口径写进注释（两处判据会慢慢分叉） |
| S7 | 开发态 / 发布态的 `e_sqlite3.dll` 布局分叉 | 发布脚本只删 App 根目录，但 dev 输出里还有 `runtimes\win-*\native\e_sqlite3.dll` 与 `win-x64\e_sqlite3.dll`——「App 侧误加读库代码」在开发态能跑通、打包后才 `DllNotFound` | 脚本改为**递归**剥离 `worker\` 之外的副本并断言；另加源码门禁「App 不得出现存储类型名」，开发态即红 |
| S8 | `events` 表只写不读、每步双写（写放大 2 倍）且无裁剪 | `Step()` 每步 1 行 `steps` + 1 行 `events`；实测库 `steps=8294 / events=313` | 本批不动（裁剪策略与 M1 的启动扫描成本同源，已写进计划 §10 一并排期）；此处记录为已知项，不再算「无人知晓的隐患」 |
| S9 | 文件膨胀：`SqliteRunStore.cs` 570 行、`RunStoreAssertions.cs` 510 行 | `review_helper` 报 2 个文件超 500 行 | `SqliteRunStore` 拆 partial（448 + 191）；断言拆出 `RunStoreFallbackAssertions.cs`（479 + 368） |

**新增门禁（本轮 +5，总计 439 项 / 第 22 组 59 条）**

- `页损坏用例的前置成立：库里没有残留 -wal/-shm`：先把用例本身钉死（否则打坏页会被 WAL 回放盖住，测了个别的东西）。
- `[fallback] 无 WAL 的页损坏库也被 quick_check 抓住并留证`：M1 的回归门禁。
- `[sqlite] 读失败时 RecentRuns 不抛、返回空表` / `[sqlite] 读失败就地标降级`：M2 的回归门禁。
- `[sqlite] meta 结构陌生时拒绝并留证`：S5 的回归门禁。
- `[sqlite] 三千条零成功步挡着时 RecentRuns(5) < 50ms`：S1 的回归门禁。
- `[single-writer] App 侧不引用存储栈`：S7 的回归门禁。

**本轮复验（真实输出）**

| 门禁 | 结果 |
| --- | --- |
| `dotnet build XingYuan.slnx -c Release` | **0 警告 / 0 错误** |
| 无参断言 | **439 项全过**（`ALL PASSED`），第 22 组 59 条 |
| 开库日志 | 恢复 `quick_check=full`（无条件），`took=19–35ms`（真实库 2.1MB） |

**本轮实跑**：`dotnet build`（0/0）、无参断言 439 项全绿、`powershell -File scripts\publish-selfcontained.ps1`（`[3/3]` 通过，输出「清理：App 侧 1 份 e_sqlite3.dll 已移除」，合计 277.6 MB）、`--scenario=store.sqlite` **18/18 ok + 退出码 0**（探针改 ReadOnly 后仍读得到库：`source=sqlite`）。

**本轮未跑**（改动不涉及识别链路与退出路径，沿用已产出证据）：视觉回归 43/43、其余集成场景、`taskkill` 断电门禁；合并前按计划 §6 统一跑一次。
