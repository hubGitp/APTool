# 星原工具（XingYuan）

《蓝色星原：旅谣》外部辅助工具的底层框架。目标是把竞品（AzurAssistant、ok-ap、BetterGI、merchant、APbetterMap、APC 等）里被验证过的机制做进一套自己的、可测试、可回放、可恢复的底座，再往上堆功能。

原则：**不读游戏内存、不注入 DLL、不改游戏文件、不执行工坊代码、不做网络拦截**。全部能力由“截图 → 识别 → 模拟键鼠”构成。

## 当前状态：Phase 0（地基）

| 能力 | 状态 |
| --- | --- |
| 解决方案与 Core（几何/帧池/采集契约/输入租约/任务图/寻路/路线/IPC/台账/日志） | 完成 |
| Worker 独立进程（命名管道、心跳、指令分发、F10 紧急停止） | 完成 |
| 采集 | BitBlt 已实现（1080p 实测约 26fps）；WGC 待接入 |
| 输入 | SendInput + 释放兜底 已实现 |
| App | WPF 壳：启动/停止 Worker、状态卡、日志 |
| 冒烟测试 | 24 项断言全过；含 IPC 集成模式 |

## 构建与运行

```powershell
dotnet build XingYuan.slnx -c Release
dotnet run --project tests/XingYuan.Tests.Smoke -c Release        # 24 项断言
dotnet run --project src/XingYuan.App -c Release                  # 图形界面
```

Worker 也可单独启动（App 会自动拉起它）：

```powershell
src\XingYuan.Worker\bin\Release\net10.0\XingYuan.Worker.exe --pipe XingYuan.Worker.<用户名>
```

IPC 闭环自检（不需要游戏在跑也能验证指令/心跳）：

```powershell
tests\XingYuan.Tests.Smoke\bin\Release\net10.0\XingYuan.Tests.Smoke.exe --pipe XingYuan.SmokeTest
```

## 目录

```
src/XingYuan.Core      net10.0，平台无关：帧池、采集契约、输入租约、任务图、导航、IPC、台账、日志
src/XingYuan.Worker    net10.0-windows：GDI 采集、SendInput、窗口查找、管道服务
src/XingYuan.App       WPF 壳
tests/XingYuan.Tests.Smoke   断言 + IPC 集成模式
docs/技术路线与功能规划.md    技术路线、性能预算、功能清单、里程碑
docs/功能清单.csv            可编辑的功能待办表
```

## 不变式

1. 一个任务运行持有一条输入租约，Dispose 必须 `ReleaseAll`。
2. 动作基于新鲜帧：帧龄 > 400ms 只能等待，不许点击。
3. 每步成功写检查点；不可逆步骤恢复前必须重新核对画面。
4. 采集 30fps、识别 10–15fps、OCR 事件驱动、任务线程不等帧。

## 许可

自有代码建议 MIT；参考过的项目均为 GPLv3 / AGPLv3 / 无许可，**只借鉴机制、实现全部重写**。游戏画面、地图与图标版权归权利人所有，第三方素材不进发布包。

