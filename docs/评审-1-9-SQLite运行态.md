# 1-9 运行态 SQLite 迁移（评审）

> 规格：`docs/计划-1-9-SQLite运行态.md`（方案快照 `.pi/plan/1-9-运行态-sqlite-迁移方案-含项目现状分析与下一步取舍-20261209-2258.md`）
> 结论：**可交付**。无 P0；P1 两条（文件行数超目标、场景无法自重启）已在 §3 说明取舍，不阻塞合并。

## 1. 审查范围与方法

- 覆盖本批全部改动：`Storage/` 四个文件、四个接线点（`TaskLauncher` / `LaunchStep` / `StateSnapshot` / `WorkerHost`）、Worker 启动参数、两份测试文件与 `Program.cs` 的 8 行路由、发布脚本 `$checks`、README 与路线图口径。
- 方法：先按"外部可见变化 → 语义是否逐条对齐 → 降级路径是否留痕 → 门禁是否真的跑过"四段自查，再实跑全部门禁取原始输出（§2）。未使用子 Agent（本会话无子 Agent 模式）。
- 只读核对点：`IRunStore` 契约未被改写；`TelemetryRunStore` 仍在 `IRunStore` 层；采集/输入/视觉/任务调度与 App XAML 均未改动。

## 2. 门禁实跑结果（本会话真实输出）

| 门禁 | 命令 | 结果 |
| --- | --- | --- |
| 构建 | `dotnet build XingYuan.slnx -c Release` | 成功，**0 警告 / 0 错误** |
| 无参断言 | `XingYuan.Tests.Smoke.exe` | **402 项全过**（`ok=402 fail=0`，末行 `ALL PASSED`）；新增第 22 组 22 条 = jsonl 10 + sqlite 12 |
| 视觉回归 | `--eval-scenes D:\Download\_gray --anchors=data/scenes/anchors.json` | **43/43 = 100%**（combat 7/7、dialog 2/2、home 7/7、loading 3/3、login 5/5、map 6/6、shop 5/5、world 8/8），识别未受存储更换影响 |
| 集成场景 | `--pipe <name> --scenario=store.sqlite` | **17/17 ok，退出码 0** |
| 一次性导入 | 真实数据目录首次以 sqlite 启动 | `run store: 已从 JSONL 导入 1558 个运行（原文件保留，可回退）`，随后 `run store: sqlite (…\runs.db) rebuilt runs=1558 in 0ms` |
| 重启不再导入 | 杀进程后重启 | `run store: sqlite (…\runs.db) rebuilt runs=1561 in 1ms`（无第二次导入；`meta.jsonl_imported_at` 生效） |
| 断电（计划 §6） | 任务等待中断时 `taskkill /F /IM XingYuan.Worker.exe` → 重启 → 直开库 | 死掉的 run `…-capture.longrun-3`：`status=Canceled done=2 hasEnd=False err=interrupted`；`TryLoadLedger` 成功、`steps=3`、`HasEnd=False`——步骤可**完整**读回，不是部分步骤 |
| 打包 | `powershell -File scripts\publish-selfcontained.ps1` | 成功，`out\app` 合计 279.5 MB，`[3/3] 校验产物` 通过 |
| 包内原生库 | 列目录 | `out\app\worker\e_sqlite3.dll` 2,008,576 B；`Microsoft.Data.Sqlite.dll` 450,560 B；`SQLitePCLRaw.{core,batteries_v2,provider.e_sqlite3}.dll` 齐全 |
| 包内实跑 | 用 `out\app\worker\XingYuan.Worker.exe` 再跑一次 `store.sqlite` | **17/17 ok**（首次写库即证明原生库可用） |

> 断电门禁里的 `status=Canceled` 是中断收尾写入的状态值，不是"被取消"的语义冲突：判可续看的是 `HasEnd=False` + `err=interrupted`，`RecentRuns` 与 `DescribeResumable` 都按后者判定。

## 3. 偏差与取舍

1. **`SqliteRunStore.cs` 459 行，超出计划 §3.2 的 ≤420 目标**（未超 600 硬红线）。多出的主要是：`quick_check` + 改名留证的降级路径、四张表建表与索引、`Import` 的幂等事务，以及对齐 9 条语义的注释。拆成"表结构 + 读路径 / 写路径"两个文件会让"单连接 + 单锁"这个前提变成跨文件约定，反而更容易写错，故不拆；已在计划与路线图 §11 同步记录。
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
