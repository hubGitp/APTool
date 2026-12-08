# 0-3 / 0-4 实施计划：WGC 主路径 + GPU 侧 ROI 裁剪与 BGR24 打包

> 状态：计划稿（执行前）。目标是一次性把 M1 的采集另一半做完，让 `IFrameSource` 有 WGC 与 BitBlt 两个实现，且回读只发生在 ROI 上。

## 1. 目标与门禁

对应 `docs/功能清单.csv` 的 `0-3`、`0-4`，门禁沿用 §8：

| 项 | 验收口径 | 怎么测 |
| --- | --- | --- |
| `0-3` WGC | 1080p 窗口化 ≥30fps，丢帧 <5%，被遮挡仍出帧 | 自建 1080p 测试窗口，跑 WGC/BitBlt 对照；再叠一个前置窗口挡住它做对照 |
| `0-3` 降级 | WGC 不可用（版本/独占全屏/权限/设备失败）时自动回 BitBlt 并说明原因 | 强制 `captureMode=BitBlt`，以及模拟设备失败分支 |
| `0-4` 回读 | 单帧回读（GPU→CPU + 打包）<6ms @1080p 全帧；ROI 模式下按 ROI 线性下降 | `copyMs` 埋点 + 外部采样 |
| `0-4` CPU | 同分辨率下较 BitBlt 降 ≥30% | 同一窗口交替跑两种模式，取稳定段 CPU |

不通过就回退到 `5777e06`，不带着“能跑但慢”的实现往下走。

## 2. 前置结论（已探针验证，非假设）

- `net10.0-windows10.0.19041.0` 可还原到 `Microsoft.Windows.SDK.NET.Ref 10.0.19041.57`，`Windows.Graphics.Capture` / `DirectX.Direct3D11` 可直接 `using`；探针编译通过。
- 本机（Win11 10.0.26200）实测走通完整链路：`D3D11CreateDevice(Hardware, BgraSupport)` → `CreateDirect3D11DeviceFromDXGIDevice`（`d3d11.dll` 导出）→ `RoGetActivationFactory("Windows.Graphics.Capture.GraphicsCaptureItem", IID_IGraphicsCaptureItemInterop)` → `CreateForWindow` → 帧池 → 帧 → `IDirect3DDxgiInterfaceAccess::GetInterface(ID3D11Texture2D)` → staging → Map，中心像素读回 `BGR=(0,0,255)`，与红色窗口一致。
- 关键 GUID（已核实）：`IGraphicsCaptureItemInterop=3628E81B-3CAC-4C60-B7F4-23CE0E0C3356`、`GraphicsCaptureItem=79C3F95B-31F7-4EC2-A464-632EF5D30760`、`IDirect3DDxgiInterfaceAccess=A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1`、`IDXGIDevice=54EC77FA-1377-44E6-8C32-88FD5F44C84C`。
- 两个坑已实测：`WindowsCreateString` 的长度必须等于字符串长度（传 49 → `E_INVALIDARG`）；取到空 factory 后继续读 vtable 会直接 AccessViolation，所以每一步都要先判 HRESULT。

## 3. 设计

### 3.1 依赖与工程

- `XingYuan.Worker` 的 TFM 改 `net10.0-windows10.0.19041.0`；`Core` 保持 `net10.0` 平台无关（可被测）。
- 引 `Vortice.Direct3D11` / `Vortice.DXGI`（MIT）：只用来做设备、纹理、context、Map，不手写 vtable 索引。WinRT 侧仍用 SDK 投影 + 少量 P/Invoke（`d3d11.dll`、`combase.dll`）。
- 启动即 `SetProcessDpiAwarenessContext(PER_MONITOR_AWARE_V2)`：否则 WGC 尺寸与 SendInput 坐标会被系统虚拟化，DPI≠100% 时点击偏移。

### 3.2 采集层

新增 `WgcFrameSource : IFrameSource`，与 `BitBltFrameSource` 同契约：

- 线程：一个轮询线程按 `TargetFps` 调 `TryGetNextFrame()`，不订阅事件（free-threaded 池的事件线程不可控，轮询天然“到达即取”，也避免回调里做回读）。
- 尺寸：帧池按 `item.Size` 建；每帧比对 `frame.ContentSize`/`item.Size`，变化就 `Recreate`（重建后旧帧全丢，这是 WGC 的规定）。
- 暂停：不出帧但继续 `TryGetNextFrame` 并 Dispose，防止池里积压导致 Resume 后拿到旧帧。
- 回读：staging 纹理按 ROI 尺寸缓存（尺寸变了才重建），`CopySubresourceRegion` 只搬 ROI，`Map` 后按行打包。
- 打包：`PixelPacker.BgraToBgr24(src, srcStride, width, height, dst)` 放 Core，纯函数可单测；`OutputFormat=Bgra32` 时退化为整块 memcpy（对照用）。
- 失败映射：`WgcUnsupported`（版本/工厂/设备/会话任一失败）、`WindowMinimized`（`IsIconic`）、`GeometryChanged`（ROI 与客户区无交集）、`Timeout`（3s 无帧）。

### 3.3 选择与降级

`WorkerHost` 不再硬编码 `BitBltFrameSource`：

- `Mode=Wgc`：先试 WGC，失败按 `captureMode=auto` 语义回 BitBlt，并把 `captureFallback=<reason>` 写进状态与日志（**显式降级，不静默**）。
- `Mode=BitBlt`：只跑 BitBlt（用户显式要求）。
- `Mode=Auto`（新增枚举值）：平台满足 WGC 就 WGC，否则 BitBlt。
- `SetConfig` 允许 `captureMode` 在运行期切换：内部 `Stop → 新建实现 → Start`，失败回滚到旧实现并报错。

### 3.4 状态与诊断

`QueryState` 增补：`captureFallback`、`frameSize`（`w×h`）、`outputFormat`、`framePoolSize`、`readbackMs`（GPU→CPU）、`packMs`（打包）。`copyMs` 保留为两者之和，兼容旧读取方。

`CapturePreview` 从“明确报错”改为真实实现：返回当前帧的尺寸/格式/序号/帧龄 + ROI 区域 B/G/R 均值（不是原图字节，避免 4MB 管道上限）。这条同时关掉评审遗留的 P1「CapturePreview 未实现」，也是像素级验收手段。

### 3.5 配置补丁扩展

`CaptureConfig` 接受新键：`outputFormat`（`bgr24|bgra32`）、`framePoolSize`（2–4）。这两个键现在会被 `unknown-key` 拒绝，属于评审遗留 P2。

## 4. 测试矩阵

1. 单测（Core）：打包正确性（含 stride≠width*bpp 的 padding）、ROI 越界裁剪、配置新键合法/非法。
2. `capture.wgc` 场景：客户端自建纯红 1080p 窗口 → `StartTask(hwnd=…)` → 断言 `captureMode=Wgc`、`fps≥25`、`frameSize` 与客户区一致、`CapturePreview` 的 `rAvg≈255` 且 `g/b≈0`。
3. ROI：`SetConfig region=左上 1/4` → 断言帧尺寸等于 ROI、均值不变；`region=null` 还原。
4. 降级：`SetConfig captureMode=BitBlt` → 断言模式切换成功且仍能取到帧；`captureMode=Wgc` 切回。
5. 既有两个场景（`config-pause`、`pause-task`）必须仍全绿。
6. 性能：1080p 全帧 vs 1/4 ROI 的 `copyMs`/fps/CPU/WS 采样，落 `docs/perf/`。
7. 发布：自包含 + R2R 后包内跑场景 2 与 4（投影程序集随包、`worker\` 能独立起）。

## 5. 风险与处置

| 风险 | 处置 |
| --- | --- |
| WinRT 投影让 Worker 包体/启动变重 | 发布后比大小与冷启动；只让 Worker 背这个依赖，App/Core 不引 |
| 无 GPU 机器走 WARP，性能不达标 | 设备创建 Hardware 失败自动 WARP，状态里标 `device=warp`，不谎报 |
| RDP/锁屏下 WGC 无帧 | `Timeout` 3s 判失败并降级 BitBlt，状态给原因 |
| 独占全屏抓不到 | 同上看门狗，日志明确“切换无边框窗口化” |
| 尺寸变化重建池丢帧 | 重建计入 `dropped`，不算失败；重建频率做限流（1s 内不重复重建） |
| 打包后缺 `WinRT.Runtime.dll` | 发布脚本加产物校验（`Microsoft.Windows.SDK.NET.dll`、`WinRT.Runtime.dll`、Vortice 三件套） |

## 6. 改动清单（文件级）

- `src/XingYuan.Worker/XingYuan.Worker.csproj`：TFM、两个 Vortice 包。
- `src/XingYuan.Worker/WgcFrameSource.cs`（新）、`src/XingYuan.Worker/D3DInterop.cs`（新）、`src/XingYuan.Worker/Native/D3D11Native.cs`（新，P/Invoke）。
- `src/XingYuan.Core/Frames/PixelPacker.cs`（新）、`src/XingYuan.Core/Capture/IFrameSource.cs`（`CaptureMode.Auto`、注释）、`src/XingYuan.Core/Capture/CaptureConfig.cs`（新键）。
- `src/XingYuan.Worker/WorkerHost.cs`：实现选择/降级、`hwnd` 入参、`CapturePreview`、状态字段。
- `src/XingYuan.Worker/Program.cs`：DPI 感知。
- `tests/XingYuan.Tests.Smoke/Program.cs`：打包单测、`capture.wgc` 场景与测试窗口。
- `scripts/publish-selfcontained.ps1`：产物校验补充。
- `docs/功能清单.csv`、`docs/技术路线与功能规划.md`、`README.md`：状态与不变式。

## 7. 回退

任一阶段失败：`git reset --hard 5777e06` 即回到“只有 BitBlt”的可用状态；WGC 相关文件均为新增，不污染既有链路。
