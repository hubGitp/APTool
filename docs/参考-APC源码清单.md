# 参考资料：AzurPromiliaCopilot（APC）

> 登记时间：2026-12-08。**只作为参考，不拷代码、不拷素材进本仓库。** 移动端适配尚未开始，此条仅备查。

## 来源

- 本地文件：`D:\Download\AzurPromiliaCopilot-main.zip`（解压于 `D:\Download\_apc_src\AzurPromiliaCopilot-main`）
- 上游：`X-Zero-L/AzurPromiliaCopilot`，基于 Alas 框架分支 `Alasio`，Python
- 许可证：**GPLv3**。素材又源自游戏自身画面，直接拷入本项目会给分发带来许可与版权问题

## 里面有什么

| 目录 | 内容 | 数量/规格 |
| --- | --- | --- |
| `collection/` | 整屏截图，按玩法分组（abyss / base / combat / home / map / story / login / shop / grow / kibo…） | **447 张，1280×720，平均 567KB** |
| `assets/` | 裁剪好的按钮/图标/文字条模板，供模板匹配 | **1248 张**，单张 1–10KB |
| `module/device/screenshot.py` | 采集实现：`SCREEN_SIZE = (1280, 720)`，走 ADB `screencap` | 安卓/云端口径 |
| `module/{base,ui,ocr,device}` | 页面状态机、按钮封装、OCR、设备层 | Alas 风格 |
| `tasks/` | 各玩法任务流程（委托、日渡尘影、野外战斗、收获、家园排产等） | — |
| `docs/DATA.md` | 关卡/地图/传送点数据来自官方客户端解包（另有 `AzurPromiliaData` 仓库） | 离线生成，运行时只 import |

## 对当前项目的定位

- **不能用的地方**：整屏截图是**移动端布局**（虚拟摇杆、技能轮盘、手机 HUD），本工具跑 PC 客户端（`AzurPromilia.exe` + WGC 窗口捕获），HUD 与页面布局不同。所以这批图**不能**当 `1-1` 的训练/验收主集。
- **能用的地方**：
  1. 页面清单参考——游戏里有哪些页面、每个页面的大致构成，可以拿来对齐我们的状态枚举；
  2. 难例库——加载黑屏、半透明弹窗、结算页这类跨端相似的画面，可用于交叉验证分类器特征是否选偏；
  3. 设计参考——状态机写法、区域坐标定义、OCR 抓取方式，只借鉴思路不搬代码。
- **移动端适配**：尚未开始。若将来做安卓/云游戏端，这批 1280×720 素材才有直接复用价值（即便如此也要先解决 GPL 与素材版权）。

## 结论

`1-1` 主集仍以 PC 真机截图为准（起步 25–30 张，按状态分文件夹放 `data/scenes/`）。本包仅做“页面清单 + 难例 + 设计参考”，不进入仓库、不进入发布包。
