# 星原工具（XingYuan）

《蓝色星原：旅谣》外部辅助工具的底层框架。目标是把竞品（AzurAssistant、ok-ap、BetterGI、merchant、APbetterMap、APC 等）里被验证过的机制做进一套自己的、可测试、可回放、可恢复的底座，再往上堆功能。

原则：**不读游戏内存、不注入 DLL、不改游戏文件、不执行工坊代码、不做网络拦截**。全部能力由“截图 → 识别 → 模拟键鼠”构成。

## 当前状态：P0–P2 已落地（地基 / 能跑日常 / 能自动跑图），P3 长尾待开发

逐项状态以 `docs/功能清单.csv` 的「状态」列为准；路线与里程碑见 `docs/技术路线与功能规划.md`。下表是 P0 地基的底座能力：
| 能力 | 状态 |
| --- | --- |
| 解决方案与 Core（几何/帧池/采集契约/输入租约+守门/任务图/寻路/路线/IPC/台账/日志/时钟/Job 对象） | 完成 |
| Worker 独立进程（命名管道、心跳、指令分发、F10 紧急停止、单实例） | 完成 |
| 采集 | WGC 主路径（Windows.Graphics.Capture + D3D11，1080p 30fps、丢帧 0）+ BitBlt 兜底（CreateDIBSection + 缓存 DC）；GPU 侧 ROI 裁剪后回读，Bgra32/BGR24 可选 |
| 输入 | SendInput + 释放兜底 + 前台/几何守门（失焦即拒发） |
| App | WPF 壳：启动/停止 Worker、状态卡、日志；Job Object 收尸，单实例 |
| 冒烟测试 | 1420 项 Core 断言 + 23 个集成场景（config-pause / pause-task / pause-natural-end / capture.wgc / capture.static / capture.perf / capture.leak / replay.determinism / replay.stop / replay.settle / record.stop / input.drift / input.heldkeys / interruption.minimize / diagnostics / resume.checkpoint / resume.realtime / chain.sequence / chain.failpolicy / pickup.rows / dialog.skip / store.sqlite / teleport.go）全过 |

## 构建与运行

```powershell
dotnet build XingYuan.slnx -c Release
dotnet run --project tests/XingYuan.Tests.Smoke -c Release        # 1420 项 Core 断言
dotnet run --project tests/XingYuan.Tests.Smoke -c Release -- --suite=p3-storage        # P3 单组门禁（业务库存储组件，约 8 秒）
dotnet run --project tests/XingYuan.Tests.Smoke -c Release -- --p3-bench=p3-storage     # P3 基准，只记录耗时与体积，不判定
dotnet run --project src/XingYuan.App -c Release                  # 图形界面
pwsh scripts/import-mapdata.ps1                                 # 把星原地图助手的点位与瓦片转成本机默认地图数据（发布前必跑，否则发布校验不过）
pwsh scripts/publish-selfcontained.ps1                            # 自包含 + R2R 发布到 out\release（根下 app\ worker\ updater\）
```

Worker 也可单独启动（App 会自动拉起它）：

```powershell
src\XingYuan.Worker\bin\Release\net10.0-windows10.0.19041.0\XingYuan.Worker.exe            # 自行按 %LocalAppData%\XingYuan\pipe.token 生成管道名
src\XingYuan.Worker\bin\Release\net10.0-windows10.0.19041.0\XingYuan.Worker.exe --pipe XingYuan.Worker.<用户名>.<令牌>
```

管道名默认带 16 字节随机令牌（`%LocalAppData%\XingYuan\pipe.token`），目的是让同机其它进程猜不到名字——`NamedPipeServerStream` 默认安全描述符允许本机任意用户连接，令牌是最低成本的第一道防线。

`--data <目录>` 把整个数据目录换个位置（日志 / `held-keys.json` / `runs.db` / `runs/` 全在它下面），默认仍是 `%LOCALAPPDATA%\XingYuan\worker`。集成场景与探针读的也是这个目录，所以跑门禁一律配一对：

```powershell
src\XingYuan.Worker\bin\Release\net10.0-windows10.0.19041.0\XingYuan.Worker.exe --data .\Temp\xy-data --pipe XingYuan.Worker.test
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe XingYuan.Worker.test --data=.\Temp\xy-data --scenario=store.sqlite
```

单实例 Mutex 跟着数据目录走（自定义目录追加路径指纹），所以测试 Worker 不会顶掉你正在用的那个（退出码 2）。

Worker 退出码：`0` 正常 / `2` 已有实例 / `3` 启动参数异常 / `4` 管道绑定失败 / `5` 运行时致命异常。

IPC 闭环自检（不需要游戏在跑也能验证指令/心跳）：

```powershell
$pipe = "XingYuan.Worker." + $env:USERNAME + "." + (Get-Content "$env:LOCALAPPDATA\XingYuan\pipe.token" -Raw).Trim()
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe --scenario=config-pause  # 热更新 + 暂停/恢复
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe --scenario=pause-task    # 任务级暂停接续
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe --scenario=pause-natural-end # 没有在跑的任务时 Resume 必须落回空闲（界面计划第十节第一条）
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe --scenario=capture.wgc   # WGC 出帧/ROI/格式热更/降级往返
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe --scenario=capture.perf  # WGC vs BitBlt 性能对比（需前台可见窗口）
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe --scenario=replay.determinism  # 录制→回放 5 次，校验动作序列一致
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe --scenario=replay.stop       # 回放期间 Stop 被受理（回包 ≤1s）+ 未知 taskId 被拒绝
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe --scenario=replay.settle     # 回放被 Stop 后回包自报 settled、状态与输入后端立即回到真实、并能立刻接新任务（循环 20 次）
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe --scenario=record.stop       # 录制期间任务持有租约时仍能还原输入后端
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe --scenario=interruption.minimize # 最小化→任务等住不失败→还原→自己跑完（“8h 不误点”的自动验收）
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe --scenario=capture.leak          # WGC 启停 10 轮的句柄门禁（≤ 基线+100）
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe --scenario=resume.checkpoint # 断点续跑：失败后带 resumeFrom 重启，前 5 步写 skipped(completed)、从失败那步接着跑
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe --scenario=resume.realtime   # 声明不支持续跑的实时任务：续跑被拒、状态不变、可续列表不列它（界面计划第十节第二条）
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe --scenario=chain.sequence    # 一条龙串行：两段各写一份台账、采样期间状态一次不掉回 idle
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe --scenario=chain.failpolicy  # 段级失败策略：stop 停在失败段、continue 跳过并记 partial:1
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe --scenario=pickup.rows     # 自动拾取：模板/条带参数真的进了任务、结论真的进台账、坏模板与坏参数变成失败理由
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe --scenario=dialog.skip     # 剧情跳过：桌面上没有过阈值的控件时一次都不点（fail-closed），锚点缺失/写坏/缺控件/坏参数各成一条失败理由
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe --scenario=teleport.go   # 1-7 传送全流程：锁定输入进任务、每条失败理由对上、绝不自动重跑、不可逆动作一次不点
```

集成场景依赖 Worker 的任务：`capture.smoke` 是产品功能、常驻注册（只验帧、不发输入），`capture.longrun` / `demo.actions`
仍由 `--selftest` 控制。App 拉起 Worker 现在带 `--selftest off`，所以发布包不再携带会真发鼠标事件的 `demo.actions`，
而「冒烟」按钮（只发 `capture.smoke`）仍可用。

录制/回放（0-6 骨架，用于“改识别前先复现”）：

```powershell
# 录制：先起采集，再开录；录制期间的真实输入会被记录（转发优先，录制不改时序）
RecordStart → { name }            # 产出 %LOCALAPPDATA%\XingYuan\worker\recordings\<name>\
RecordStop                        # 回 { directory, frames, actions }
ReplayRun → { recording, timeoutMs }   # 用录制帧 + 假输入重演，回 { hash, actions, expected }
```

回放不碰系统键鼠（`FakeInputBackend`），判定一致性靠 `ActionSequence.Hash`（`kind|A|B` 序列的 SHA256 前 16 位，**不含时间与帧序号**——时间会抖、帧序本来就不可能相同）。录制是 GB 级素材，Worker 启动时只保留最近 10 段。

App 支持 `--autostart`：启动即拉起 Worker 并连接（开机自启/无人值守场景，也用于看门狗实测）。

更新：设置页「下载并覆盖」只负责把清单上的文件搬进暂存目录，真正的覆盖交给独立更新器 `updater\XingYuan.Updater.exe`
（运行时整包复制到 `%TEMP%\星原助手更新\<8位>`，从安装目录之外跑），它等 App 与本次 Worker 都退出后才动文件。
等进程超时（退出码 3）、另一个更新器正在处理同一安装目录（4）、覆盖失败（1）都不改目标目录，原因写进
`更新\上次更新结果.json`，下次启动报一次。开发态没有 `updater\` 时设置页会明确拒绝更新，不会退回“App 一边跑一边覆盖自己”。
更新清单里的路径一律相对**发布根**书写（如 `app\XingYuan.App.exe`、`worker\XingYuan.Worker.exe`）；发布根由
`InstallLayout.Root` 从程序目录往上认一次（上一级同时有 `worker\XingYuan.Worker.exe` 与 `updater\` 才是发布根，否则就按程序目录），
所以代码与脚本里都不写机器绝对路径，`更新\`、`更新包\`、`更新备份\` 也留在 App 目录里，不污染发布根。

### 发布目录

产出照「星原地图助手 发布版」的规矩：根下只有一个入口 `APTool.exe`，其余每个组件各占一个文件夹；入口与三个目录必须同级，别单独移动其中任何一个。

```
out\release\
├─ APTool.exe  入口（薄启动器单文件；自包含 .NET 的运行时 DLL 必须与 exe 同目录，所以它只负责拉起 app\XingYuan.App.exe）
├─ app\        XingYuan.App.exe + 自包含运行时（真正的界面）
├─ worker\     XingYuan.Worker.exe + data\map\ + anchors.json 等随包资产
└─ updater\    XingYuan.Updater.exe（单文件，App 先复制到临时目录再运行）
```

发布脚本的 `[5/5] 校验产物` 步带布局门禁：根下只允许 `APTool.exe` 一个文件与这三个文件夹，多一个散落文件或多一个多余目录直接红。
入口转交命令行（`--autostart` 等照旧），拉起界面后自己立即退出，Worker 的生命周期仍由 App 的 Job Object 管。
入口是静态启动器：它不参与增量更新（清单里没有它），换布局或改入口时得整包重发。
旧布局（App 在根、`worker\` 同级）的包仍能启动，但升级到新布局需要重装一次（更新器按清单相对发布根覆盖）。

### 增量分发

老用户更新不再传 370 MB 的整包。`scripts\publish-delta.ps1` 拿 `out\release` 与「基线」（上一版发布的清单）逐文件比 sha256，
只把变化的文件打进包；清单仍然列全部文件，App 侧用 `UpdateApplier.PendingFiles` 按同一口径判「本地哈希一致就跳过」，
只把变化的那几个搬进暂存目录。不做二进制差分包，也不做断点续传——一个文件变了就整文件替换。

```powershell
# 发全量包时顺手记一次基线（只写 out\dist\基线.json，不打包）
powershell -File scripts\publish-delta.ps1 -BaselineOnly

# 平时：相对基线出增量包 → out\dist\<版本>\
powershell -File scripts\publish-delta.ps1

# 基线也可以直接给清单或发布目录
powershell -File scripts\publish-delta.ps1 -Base out\dist\基线.json
powershell -File scripts\publish-delta.ps1 -Base D:\备份\上一版\release
```

产物 `out\dist\<版本>\`：`清单.json` 加只含变化的文件（路径相对发布根，如 `app\XingYuan.Core.dll`）。
第 4 步自校验：基线加本包必须能还原成本次发布清单，夹带没变化的文件、缺文件、哈希或大小不符都直接红。

下发：把 `<版本>` 目录里的东西整体复制到 `<安装根>\app\更新\`（清单、暂存、备份都留在 App 目录），
在设置页点「检查更新」→「下载并覆盖」。结果文案是「清单版本 X：共 N 个文件，需要更新 M 个……跳过 N-M 个未变化」；
包里缺文件会明确报「增量包只带变化的文件……请改用全量包」。

规矩：新装用户永远用 `out\release` 全量包；根下入口 `APTool.exe` 不进清单（见上一节），清单只把它的 `launcher.size/sha256` 记下来，
入口变了脚本黄字提示「这次要连入口一起发全量包」。

## 目录

```
src/XingYuan.Core      net10.0：帧池、采集契约、输入租约+守门、回放（录制/回放帧源/假输入）、任务图、导航、IPC、台账、日志、时钟、坐标换算、Job 对象
src/XingYuan.Worker    net10.0-windows10.0.19041.0：WGC + GDI 采集、GPU 侧 ROI 裁剪、SendInput、窗口查找、管道服务
src/XingYuan.App       WPF 壳 + Job Object 挂载
src/XingYuan.Launcher 发布根入口 APTool.exe：单文件裁剪的薄启动器，只负责拉起 app\XingYuan.App.exe（转交命令行后立即退出）
tests/XingYuan.Tests.Smoke   1420 项 Core 断言 + 23 个 IPC 集成场景
src/XingYuan.Updater   独立更新器：等 App 与 Worker 退出、抢安装目录互斥、用 UpdateApplier 覆盖/回滚（发布到 updater\ 子目录）

# 场景识别引导集回放（离线 Gray8 裸帧 + 编译好的锚点）
python tools/dump_gray.py data/scenes/raw Temp/_gray
tests/XingYuan.Tests.Smoke/bin/Release/net10.0/XingYuan.Tests.Smoke.exe --eval-scenes Temp/_gray --anchors=data/scenes/anchors.json
scripts/publish-selfcontained.ps1   自包含 + R2R 发布到 out\release（根下只有入口 APTool.exe 与 app\、worker\、updater\）
scripts/publish-delta.ps1        按基线出增量包：清单列全部文件、只带变化的文件 → out\dist\<版本>\
docs/技术路线与功能规划.md    技术路线、性能预算、功能清单、里程碑、评审修复记录
docs/功能清单.csv            可编辑的功能待办表
docs/评审-地基框架与打包隐患.md   评审报告（P0/P1/P2 清单与处置结果）
```

## 不变式

1. 一个任务运行持有一条输入租约，Dispose 必须 `ReleaseAll`。
2. 动作基于新鲜帧：**确认龄** > 400ms 只能等待，不许点击。「确认龄」= 采集线程最后一次确认“手里这帧就是当前画面”到现在的时间。WGC 只在画面变化时出帧，静止页面（剧情页停住、拾取列表不动、领奖弹窗）的内容帧龄会一直涨——拿它当判据就是“静止即失明”，读不到帧也点不下去。采集线程在会话健康、已有一帧、未暂停、客户区没挪没改时每 200ms 打一次确认，**心跳只推进确认时刻**：不发布新帧、不改 `Meta.TimestampTicks`、不推进序列号，所以 `PickupRunner` 的“点击之后采到的帧”确认闸、录制去重、场景序列去重仍靠内容时间戳（改它等于把旧帧当新帧）。采集真断时心跳不打点，行为与改前完全一致：该等就等、该失败就失败，不会被伪装成“画面静止”。
3. 每步成功写检查点；不可逆步骤恢复前必须重新核对画面。
4. 采集 30fps、识别 10–15fps、OCR 事件驱动、任务线程不等帧。
5. **发键/点击前一律过 `InputArbiter.Preflight`**：目标窗口不在前台或客户区几何变化就抛 `InputBlockedException`，任务按“需要恢复”结束。
6. **坐标只有一个换算入口**：`Coordinates.FrameToScreen`。帧内像素 = 客户区坐标，屏幕坐标 = 客户区原点 + 像素，禁止各处自己加偏移。
7. **时间只有一个刻度**：`Clock.NowTicks()`（Stopwatch）。帧时间戳、帧龄、任务计时全部用它，不许混 `TickCount64`。
8. **采集帧格式由 `capture.outputFormat` 决定**（`bgr24` 默认 / `bgra32`），不再固定：BGR24 在采集线程一次打包完成（1080p 约 1.2ms），下游直接按 3 字节步进读；需要灰度仍由 ROI 消费方自己转。
9. **暂停是两件事**：采集停出帧（`fps=0`）、任务停在节点边界；`Resume` 后必须先等到一帧新鲜的再动作，不许拿暂停前那帧做判断。
10. **配置改动一律可拒绝**：`SetConfig` 非法值/未知键/越界区域必须回明确错误名，禁止“看起来成功其实没生效”。
11. **Worker 失联判定是两段**：2.0s 疑似 → 探活 0.5s → 判死；判死前先判进程是否还活着（活着才值得走优雅 Stop），5 分钟内自动重启 3 次即停手。
12. **`FrameMeta.ClientRect` 必须含 ROI 偏移**：WGC/BitBlt 两个实现都要把「客户区原点 + region 起点」写进 ClientRect，`Coordinates.FrameToScreen` 才在任何 ROI 下成立。
13. **降级必须留痕**：WGC 起不来就退 BitBlt，但 `state` 里要带 `captureFallback` 原因；显式指定 `captureMode=Wgc` 时，降级原因要回给调用方，不许静默降级。
14. **定时器精度只在 Worker 生命周期内提高**：`timeBeginPeriod(1)` 在启动时设、退出时必然恢复（`timeEndPeriod`），否则 30fps 会被 Sleep 粒度压到 21fps，而常驻高精度会显著费电。
15. **回放只允许假输入**：回放走 `FakeInputBackend` 并把 `Preflight` 置空——回放绝不能对真实窗口发键；一致性判定用 `kind|A|B` 序列哈希，时间与帧序号不参与，否则永远判不一致。
16. **中断是“等回来”，暂停是“等到你让我继续”**：窗口最小化 / 窗口消失 / 失焦 / 采集自报故障 → 关口闸门、任务停在节点边界、期间不发任何输入；恢复要求「窗口在前台 + 有一帧新鲜的」连续成立约 200ms 才开闸，开闸代次 +1（中断前的场景结论一律作废）。等待上限默认 120s（`StartTask` 的 `maxInterruptionMs` 可覆盖），超时才以 `interrupted:<原因>` 失败。**只有“没有新帧”不算中断**——WGC 只在画面变化时出帧，静止画面本来就是 0 新帧。这道闸门与开闸条件里的“有一帧新鲜的”只看真帧，**不认采集的确认心跳**：心跳证明的是“画面没变、还看得见”，不是“采集还活着”，拿它开闸会把“采集卡死”掩盖成“一切正常”。
17. **运行态以持久化存储为准**：`LoadCheckpoints` 的真相是落盘的运行态——默认 SQLite WAL 库 `%LOCALAPPDATA%\XingYuan\worker\runs.db`，`--store=jsonl` 一条命令回退到 `runs/*.jsonl`（回退路径保留 20 万行 / 8MB 上限与 `ledger-too-large` 语义）；内存只是正在写的那半截。SQLite 下单次运行没有行数与体积上限，超长运行照样可续（历史运行按不变式 22 裁剪）。读不全就明确 `ledger-unreadable`，**绝不返回部分步骤**。WAL 提交即事实：`run.end` 与 strict 运行用 `synchronous=FULL`，其余 `NORMAL`（进程被杀不丢已提交事务，掉电最多丢最近事务，且不会留下半条记录）。续跑只跳过「前序已成功且可逆」的步骤——图里只要有一个不可逆步骤，`CanSkip` 恒 false，整条重跑；判断/并行节点需要重算语义，含这类节点的图**整条拒绝**（`resume-unsupported:<节点>`），不许静默从头跑。没有 `run.end` 的台账视为 `interrupted` 且可续。
18. **拾取只认视觉模板、每行只点一次**：白名单是 `interact.json` 里的 32×18 模板（不引 OCR，也就没法按名字过滤），分数低于集合阈值（默认 0.82）一律不点——阈值按「点错一行比漏点一行贵」定，实测半遮挡 0.396 会被挡住、异类上界 0.151 留足余量；`guard.*` 这类黑名单名字即使分数最高也不点，只让路给下一条。取到没取到分三档判：低于 0.25 算「这一行空了」、0.25~阈值算「被压住看不清」、过了阈值但换成了别的图标算「下面那行上移顶进来」——只有第一、第三档算取到，第二档既不算数也不挪行号；再不行才看 `loot.` 命中数有没有变多，都不做数字差（没有 OCR 读不到数量）。确认必须看「点击完成之后采到的帧」（留 50ms 余量），否则每一下都会记成没确认、那件东西整局漏掉。同一行点过就不再点，但列表上移后同一行号站着新图标时必须放行——`rows=` 是「当前还在记忆里的行数」，不是点过几件。条带是参考坐标下的单列竖排（默认 `1520,300,380,360,36`），行高取 18 的整数倍，换行后重采样相位才对得上。最小化/丢焦点按 1-2 的中断闸门当暂停，不按 `no-frame` 判死；中断代次一变就清空行号记忆。

19. **剧情跳过只点「模板过阈值」的控件，选项按行号选、不猜语义**：`Dialog` 场景的 4 类控件（`page.body` / `ctl.close` / `ctl.skip` / `ctl.auto` / `option.row`）分数低于阈值一律不点——锚点阈值默认 0.82，场景阈值 0.66；`synthetic-v1` 占位模板在真机上必然掉到阈值以下，所以首版在真机的正确表现就是「一次都不点」并按 `no-controls` 正常收工（fail-closed）。选项没有 OCR，只能按位置：默认第 1 行，`choice=nth:N` 取第 N 个**存在**的行，行不存在退回第 1 行并留 `option-fallback` 痕迹；选项页必须先连续 2 帧 `page.body` 采样哈希一致才点（打字机逐字出现时哈希会抖动）。同一页在同一次中断代次内只点一次，同页最多补点 2 次、间隔 3000ms，全局冷却 ≥400ms；换页或开闸代次 +1 才恢复。优先级 `ctl.close` > 选项 > `ctl.skip` > `ctl.auto`。三种收工都是正常：`no-controls` / `budget` / `timeout`，不许报成失败。`pageHash` 只是去重键、不是进度依据（32×18 采样会撞哈希，撞了只会少点一次）。

20. **库损坏必须降级并留痕，不许静默重置**：开库先 `PRAGMA quick_check`（无条件全扫，不看上次是否正常退出），不通过（或原生库缺失）时禁止删除/重建——把 `runs.db` 连同 `-wal`/`-shm` 改名成 `runs.db.corrupt-<yyyyMMddHHmmss>`（原生库缺失不改名，库本身没坏）、WARN 留痕、`state.storageFallback` 写明原因，并自动回退 JSONL 继续干活。旧 `runs/*.jsonl` 一律只读不删；首次开空库时按每秒预算分批导入并记 `meta.jsonl_import_cursor`（整目录导完才写 `meta.jsonl_imported_at`），重复启动不重复导入。

21. **降级信号必须被消费，数据目录只有一个入口**：`state.storageFallback` 非空时 App 必须在总览页显示常驻黄条（含 `runStorePath`），诊断包 manifest 也要带 `storage` 段——只写进状态快照不算留痕，用户看不见等于没留。诊断时间线优先查库（`events` 表，**查询一律带 `LIMIT`**），读不到才退回内存步骤环并 WARN。Worker 的数据目录由 `--data <目录>` 单一入口决定，单实例 Mutex 跟着数据目录走（否则测试实例与正式实例互踢）；集成场景与探针一律跑临时目录，不写用户正式库。

22. **历史会被裁剪，但可续证据与在跑的时间线不受牵连**：启动时按保留策略删窗口外的运行（默认「最近 2000 次已收尾运行」**且**「最近 90 天」两侧都满足才删），`runs`/`steps`/`events` 同事务级联；顺序固定为「开库 → 导入旧 JSONL → 治理」，反了就会「刚导进来立刻被删」。**未收尾的运行（`has_end=0`，即可续证据）任何策略都删不到**；`events` 另有 20 万行上限、至少留 2000 条，且只删已收尾运行的事件——进行中那次的时间线必须完整。维护自带毫秒预算（默认 250ms），超了就标 `partial` 并**只在确认真有下一批时**才标记，下次启动接着删；任何异常只 WARN 留痕，绝不许把启动拖下水。删掉的页进自由列表被后续写入复用，文件到顶不再涨（不做自动 `VACUUM`：它要独占锁 + 约等体积临时空间，压在启动路径上就是偶发几秒）。日志里 `cc=` / `pages=` / `free=` / `deleted-runs=` 是这件事的可见面。

23. **地图定位只有一个出口，标定不可信就闭嘴**：小地图定位走 `MinimapLocator`（纯函数：帧进、坐标出），标定只从 `LocatorCalibration`（自带 checksum 与残差上限）来；标定缺失/版本不对/残差超限一律 fail-closed 报具名原因，绝不返回“大概在这”。缩放、旋转、小地图 ROI 三件事必须同一份标定说了算——真机标定尚未做，交付包里是能读、能校验、但一定判不可用的占位（`map-package-missing` 那类具名原因，不许猜）。

24. **传送是不可逆动作，只允许点一次**：`TeleportJob` 起跑先 fail-closed 校验（地图包 + 源哈希是否漂移 → 锚点 → 模板 → 会话是不是真的在地图上），全部过关才动手；确认按钮点一次即落 `StepConfirm` 并声明 `HasIrreversibleSteps`，于是整条不续跑（`resume-unavailable:not-resumable`），失败只报原因、**绝不自动重试**。选中传送点靠模板 id 命名约定（`tp.<节点>`，`guard.*` 黑名单），不靠 OCR 猜名字。

25. **日常领取一天一段只领一次，写前落盘**：`daily.claim` 先往 `daily-ledger.jsonl` 写一条 `intent` 并 `Flush(true)` 落盘，**确认写完才发点击**，点完再补 `done`；只有 `intent` 也算已领，所以崩溃/强杀只会少领、不会重复领。日期键按重置时刻（默认 04:00）切片，另有 20 小时护栏——跨过重置点但不足 20 小时仍判已领（`already-claimed:<段>`），免得在重置点反复空点。文件尾部被截断只修尾并 WARN（那一条按未领处理），**文件中段坏行一律 `daily-ledger-unreadable` 停手**；台账读不动或写不进时一次点击都不发。商城只看免费赠礼绝不购买，邮件只领取不删除；整条 `HasIrreversibleSteps` 且不续跑。

## 许可

自有代码建议 MIT；参考过的项目均为 GPLv3 / AGPLv3 / 无许可，**只借鉴机制、实现全部重写**。游戏画面、地图点位与瓦片数据、图标的版权归各自权利人所有；地图点位与瓦片随包分发，仅用于本工具的功能展示，不另行授权。



## 诊断包

界面右上角「导出诊断包」，或直接发命令：

```
{"method":"ExportDiagnostics","data":{"note":"复现步骤简述","includeFrame":true}}
```

产物在 `%LOCALAPPDATA%\XingYuan\diagnostics\diag-YYYYMMDD-HHMMSS.zip`（保留最近 20 个），内容：

| 条目 | 内容 |
| --- | --- |
| `manifest.json` | 生成时间、pid、版本、条目清单、是否含缩略图 |
| `state.json` | 与 `QueryState` 同结构：采集配置、fps、耗时、heldKeys、captureFallback |
| `metrics/frames.csv` | 最近 300 帧：帧号、墙钟与单调时间、帧龄、**客户区矩形 x/y/w/h**、格式、copy/readback/pack 耗时 |
| `metrics/steps.csv` | 最近 300 步：墙钟、**当时的帧号**、runId、stepId、状态、原因、耗时 |
| `logs/recent.log` | 内存环最近 400 行（进程重启也能看到重启前那几行） |
| `logs/worker-<日期>.log` | 当日日志尾部（≤5MB，超限带截断标记） |
| `recordings/<name>/meta.json` | 最近 3 段录制的头信息（**不含帧像素**） |
| `frame/latest-<seq>-<full\|roi>.bmp` | 导出瞬间那一帧的缩略图（≤960 宽），ROI 模式会显式标 `roi` |

口径：只带证据不带素材——像素只有一张、录制只有头、日志只留尾部。实测四色测试窗口约 27KB；真实游戏画面按 960×540 BMP 估算 0.5–1.5MB。
note 超过 200 字会被截断并在 manifest 里标记。
注意包内包含窗口标题与画面缩略图，外发前自行确认。
