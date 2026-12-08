# 星原工具（XingYuan）

《蓝色星原：旅谣》外部辅助工具的底层框架。目标是把竞品（AzurAssistant、ok-ap、BetterGI、merchant、APbetterMap、APC 等）里被验证过的机制做进一套自己的、可测试、可回放、可恢复的底座，再往上堆功能。

原则：**不读游戏内存、不注入 DLL、不改游戏文件、不执行工坊代码、不做网络拦截**。全部能力由“截图 → 识别 → 模拟键鼠”构成。

## 当前状态：Phase 0（地基，已过评审并修复 P0/P1）

| 能力 | 状态 |
| --- | --- |
| 解决方案与 Core（几何/帧池/采集契约/输入租约+守门/任务图/寻路/路线/IPC/台账/日志/时钟/Job 对象） | 完成 |
| Worker 独立进程（命名管道、心跳、指令分发、F10 紧急停止、单实例） | 完成 |
| 采集 | BitBlt 已实现，`CreateDIBSection` + 缓存 DC，2560×1392 实测约 21fps、1080p 约 26–30fps；WGC 待接入 |
| 输入 | SendInput + 释放兜底 + 前台/几何守门（失焦即拒发） |
| App | WPF 壳：启动/停止 Worker、状态卡、日志；Job Object 收尸，单实例 |
| 冒烟测试 | 72 项断言全过；含 IPC 集成场景（config-pause / pause-task）与 Job 回收实测 |

## 构建与运行

```powershell
dotnet build XingYuan.slnx -c Release
dotnet run --project tests/XingYuan.Tests.Smoke -c Release        # 72 项断言
dotnet run --project src/XingYuan.App -c Release                  # 图形界面
pwsh scripts/publish-selfcontained.ps1                            # 自包含 + R2R 发布到 out\app
```

Worker 也可单独启动（App 会自动拉起它）：

```powershell
src\XingYuan.Worker\bin\Release\net10.0\XingYuan.Worker.exe            # 自行按 %LocalAppData%\XingYuan\pipe.token 生成管道名
src\XingYuan.Worker\bin\Release\net10.0\XingYuan.Worker.exe --pipe XingYuan.Worker.<用户名>.<令牌>
```

管道名默认带 16 字节随机令牌（`%LocalAppData%\XingYuan\pipe.token`），目的是让同机其它进程猜不到名字——`NamedPipeServerStream` 默认安全描述符允许本机任意用户连接，令牌是最低成本的第一道防线。

Worker 退出码：`0` 正常 / `2` 已有实例 / `3` 启动参数异常 / `4` 管道绑定失败 / `5` 运行时致命异常。

IPC 闭环自检（不需要游戏在跑也能验证指令/心跳）：

```powershell
$pipe = "XingYuan.Worker." + $env:USERNAME + "." + (Get-Content "$env:LOCALAPPDATA\XingYuan\pipe.token" -Raw).Trim()
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe --scenario=config-pause  # 热更新 + 暂停/恢复
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe $pipe --scenario=pause-task    # 任务级暂停接续
```

App 支持 `--autostart`：启动即拉起 Worker 并连接（开机自启/无人值守场景，也用于看门狗实测）。

## 目录

```
src/XingYuan.Core      net10.0：帧池、采集契约、输入租约+守门、任务图、导航、IPC、台账、日志、时钟、坐标换算、Job 对象
src/XingYuan.Worker    net10.0-windows：GDI 采集、SendInput、窗口查找、管道服务
src/XingYuan.App       WPF 壳 + Job Object 挂载
tests/XingYuan.Tests.Smoke   72 项断言 + 两个 IPC 集成场景
scripts/publish-selfcontained.ps1   自包含发布（App 在根目录，Worker 在 worker\ 子目录）
docs/技术路线与功能规划.md    技术路线、性能预算、功能清单、里程碑、评审修复记录
docs/功能清单.csv            可编辑的功能待办表
docs/评审-地基框架与打包隐患.md   评审报告（P0/P1/P2 清单与处置结果）
```

## 不变式

1. 一个任务运行持有一条输入租约，Dispose 必须 `ReleaseAll`。
2. 动作基于新鲜帧：帧龄 > 400ms 只能等待，不许点击。
3. 每步成功写检查点；不可逆步骤恢复前必须重新核对画面。
4. 采集 30fps、识别 10–15fps、OCR 事件驱动、任务线程不等帧。
5. **发键/点击前一律过 `InputArbiter.Preflight`**：目标窗口不在前台或客户区几何变化就抛 `InputBlockedException`，任务按“需要恢复”结束。
6. **坐标只有一个换算入口**：`Coordinates.FrameToScreen`。帧内像素 = 客户区坐标，屏幕坐标 = 客户区原点 + 像素，禁止各处自己加偏移。
7. **时间只有一个刻度**：`Clock.NowTicks()`（Stopwatch）。帧时间戳、帧龄、任务计时全部用它，不许混 `TickCount64`。
8. 采集帧当前为 `Bgra32`（DIB 原生排列，单次 memcpy）；需要 BGR24/Gray8 的消费方在 ROI 处自行转换，不要指望采集层做格式转换。
9. **暂停是两件事**：采集停出帧（`fps=0`）、任务停在节点边界；`Resume` 后必须先等到一帧新鲜的再动作，不许拿暂停前那帧做判断。
10. **配置改动一律可拒绝**：`SetConfig` 非法值/未知键/越界区域必须回明确错误名，禁止“看起来成功其实没生效”。
11. **Worker 失联判定是两段**：2.0s 疑似 → 探活 0.5s → 判死；判死前先判进程是否还活着（活着才值得走优雅 Stop），5 分钟内自动重启 3 次即停手。

## 许可

自有代码建议 MIT；参考过的项目均为 GPLv3 / AGPLv3 / 无许可，**只借鉴机制、实现全部重写**。游戏画面、地图与图标版权归权利人所有，第三方素材不进发布包。


