# 计划 P2-D：屏幕指引覆盖层（2-5）

> 级别：L2（Core 加一层纯数学投影 + App 加一个透明窗口，不引入新依赖、不新建主题）。
> 上游见 [计划-P2-能自动跑图.md](计划-P2-能自动跑图.md) 第四节第 15 行与 §5 的 P2-D 行。
> 状态：已实现，`ProjectionAssertions` 45 项断言全绿；"截图里确实看不到覆盖层""实际帧率""真机对齐"三件事**未验证**，见评审。

## 1. 要解决什么

P2-B 之后机器知道怎么走了，但玩家在游戏里看不到"它在往哪走"。原来的可见性只有主界面里的日志和状态字，切到游戏窗口就什么都看不见。

做完之后期望的外部表现：

- 游戏画面上叠一条指引线，从人物脚下一直画到路线拐点，最后一个角标压在目标点上，旁边写着还剩多少米；
- 目标在视口外时角标贴在最近的那条边上，在背后时左上角写一句"目标在背后"，而不是画出一条横跨整屏的假线；
- 点游戏里的东西不会点到覆盖层上（鼠标穿透），覆盖层也不抢焦点、不进任务栏、不参与截图/录像；
- 覆盖层没数据就一次都不重画（没有定时器空转），不会跟游戏抢帧。

## 2. 改动范围

| 文件 | 职责 |
| --- | --- |
| `src/XingYuan.Core/Overlay/ScreenProjection.cs` | `CameraPose` / `ProjectionResult` / `ScreenVertex` / `ScreenPolyline` / `WorldDirection` 与 `TryProject`、`ProjectPolyline`、`UnprojectDirection`、`TryUnprojectGround`；纯数学，无 WPF |
| `src/XingYuan.Core/Overlay/OverlayWindowStyles.cs` | `WS_EX_*` / `WDA_*` 常量、`For(clickThrough,noActivate)`、`Merge`、`ResolveCaptureAffinity`；纯整数，不碰窗口句柄 |
| `src/XingYuan.App/Overlay/GuidanceOverlay.xaml(.cs)` | 无边框透明覆盖层窗口 + `GuidanceSurface`（`DrawingContext` 画指引线与角标） |
| `tests/XingYuan.Tests.Smoke/ProjectionAssertions.cs` | 投影/裁剪/互逆/DPI/样式位/计时共 45 条断言 |

**为什么纯函数放 Core**：`tests/XingYuan.Tests.Smoke` 只引用 `XingYuan.Core`。样式位与采集隐身的组合关系如果留在 App 里，就只能靠"上机点一下"验，而这恰恰是最容易配错的一段（配错了游戏点不动，或者被录进录像）。放 Core 后它与投影一样是离线可断言的。

**复用，不重写**：`Vec2`（`Core/Geometry.cs`）、`RoutePoint.Planar` / `RouteSegment.Points`（`Navigation/RouteModel.cs`）、角度约定沿用 `PurePursuit.HeadingOf`（0 度 = +X，逆时针为正）、参考系沿用 `Vision.Coordinates` 的 1920×1080、颜色与字体只用 `Themes/Tokens.xaml` 的键。

**本期不做**（对齐总计划第四节）：不做花哨特效（无动画、无发光、无逐帧渐变）；不做 4K/非 16:9 的独立坐标系（沿用 1920×1080 参考系 + DPI 缩放）；不做"点击覆盖层走位"的交互（`TryUnprojectGround` 只提供数学，接线留给后续）。

## 3. 关键取舍

| 取舍 | 选项 | 结论与理由 |
| --- | --- | --- |
| 相机模型 | 只给水平朝向（平面投影） | **地面平面 + 眼高**：世界点是地面点（高度 0），相机在 `EyeHeightMeters` 高处。没有眼高就画不出"远近"，折线也不会在脚下被视锥面裁断，俯仰角等于白给 |
| 屏幕基准 | 直接用设备像素 | 视口宽高是 **1920×1080 参考系**，设备像素 = 参考系 × `DpiScale`。这样 100%/125%/150% 三种 DPI 下位置严格成比例，能写成断言 |
| 视锥外与背后 | 都返回 `Visible=false` | 额外给 `Behind`：日志里要分得清"在背后"和"算出来在屏幕外"，前者要提示转身，后者只是贴边 |
| 折线跨相机平面 | 抑制整段 / 夹住端点 | **逐段参数裁剪**（近平面 + 左右上下四面，都是 t 的线性约束）：端点严格落在视口边界上，不会出现横跨整屏的假线段 |
| 采集隐身失败 | 抛异常 / 静默忽略 | **降级 + 留痕**：`CaptureExcluded=false`，原因码进 `%LOCALAPPDATA%\XingYuan\logs\overlay-*.log` 并抛 `Warning` 事件。覆盖层是锦上添花，不能因为它把主程序带走 |
| 刷新方式 | `DispatcherTimer` 定帧重画 | **推模式**：调用方喂 `(相机, 路线, 目标)`，三者没变直接 `return`。没有定时器就没有空转 |
| 扩张样式写入 | `SetWindowLong(..., desired)` | **按位或合并**：WPF 自己已经设过分层位，直接赋值会把窗口变成不透明整块 |

## 4. 验收

| 项 | 判据 | 本次结果 |
| --- | --- | --- |
| 正前方 10 米 | 落在屏幕中心附近，X 误差 < 1% 视口宽（19.2px） | 通过：误差 **0.000px** |
| 俯仰对准 | 视线压住目标时 X/Y 都进中心 1px | 通过：(960.00, 540.00) |
| 视场左右边界 | ±fov/2 落在视口左右边缘，误差 < 1px | 通过：**0.0000 / 1920.0000** |
| 相机背后 | `Visible=false` 且 `Behind=true` | 通过 |
| 视锥外 | `Visible=false`、`Behind=false` | 通过（含 30.5 度"刚越界"） |
| 折线裁剪 | 跨相机平面被裁断，输出点全在视口内、端点贴合边界 | 通过：1 段 3 点，末端 **(960.000, 1080.000)** 贴底边 |
| 投影↔反投影互逆 | 固定种子样本，误差 < 1e-6 | 通过：最大 **4.55e-13px**，24/24 命中地面 |
| DPI 缩放 | 1.0 / 1.25 / 1.5 严格成比例 | 通过：322.456 → **403.070 / 483.684** |
| 样式位 | 穿透 + 采集隐身的标志组合正确，`WDA_EXCLUDEFROMCAPTURE=0x11` | 通过：`0x080800A0` / 全关 `0x00080080` |
| 性能 | 200 点折线投影 < 1ms | 通过：**0.0199ms** |
| 采集隐身 | 截图里看不到覆盖层 | **未验证**（本环境没有游戏窗口与对照采集） |
| 帧率影响 | 覆盖层不拖游戏帧率 | **未验证**（只有纯数学计时，WPF 分层窗口合成开销没测） |
| 真实建窗 | 扩展样式与采集隐身调用在真窗口上生效 | 通过（本机探针）：`exStyle=0x080800A8`、`SetWindowDisplayAffinity(0x11)` 返回 True，三种目标状态渲染无异常 |
