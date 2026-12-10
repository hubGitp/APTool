# 评审 P2-D：屏幕指引覆盖层（2-5）

> 范围：`src/XingYuan.Core/Overlay/{ScreenProjection,OverlayWindowStyles}.cs`、`src/XingYuan.App/Overlay/GuidanceOverlay.xaml(.cs)`、`tests/XingYuan.Tests.Smoke/ProjectionAssertions.cs`。
> 方法：`dotnet build`（Release）+ 冒烟断言实跑，不是纸面推演。
> 结论：**2-5 的纯数学部分与样式位已验证**（45 项断言全绿）；覆盖层的真机行为（截图里看不到、实际帧率、与游戏场景对齐）**未验证**。

## 1. 这批判定

| 项 | 上一版状态 | 本次 | 依据 |
| --- | --- | --- | --- |
| 2-5 世界→屏幕投影 | 无 | 已完成 | 正前方/视场边界/背后/视锥外/折线裁剪/DPI 六组断言全绿 |
| 2-5 投影↔反投影互逆 | 无 | 已完成 | 固定种子 24 个样本，最大误差 4.55e-13px（预算 1e-6） |
| 2-5 覆盖层窗口 | 无 | 已完成（未上真机） | 扩展样式组合、采集隐身降级路径都是纯函数 + 断言；窗口本身的鼠标穿透/隐身效果要真机验 |
| 2-5 帧率预算 | 无 | 部分完成 | 纯数学 200 点 0.0199ms；WPF 分层窗口的合成开销**未测** |

## 2. 开发中自查出来并修掉的问题

| 编号 | 位置 | 问题 | 为什么必须修 | 修法 |
| --- | --- | --- | --- | --- |
| D-1 | `ScreenProjection.TryProject` | 调了不带相机的 `ToCamera(frame, world)` 重载，世界点没减相机位置 | 相机不在原点时全部投错，而"原点相机"的断言恰好全绿——最坏的那种假通过 | 删掉那个重载，只留 `ToCamera(frame, camera, world)`，让编译期就不可能走错 |
| D-2 | `ScreenProjection.UnprojectDirection` | 多乘了一层"参考系/视口"比例（`ScaleX/ScaleY`） | 1920×1080 时该系数恒为 1，换任何其它视口就会双重换算、反投影与投影不再互逆 | 删掉两个缩放函数，直接按 `screenX / DpiScale / ViewportWidth` 求 NDC |
| D-3 | `ScreenProjection.ToScreen` | 单点投影也把坐标夹进视口 | 视锥外与"刚好在边线上"分不开，日志里看不出"算出个怪坐标"还是"贴边" | 夹边界只留给折线顶点（`Project`），`TryProject` 返回原始坐标 |
| D-4 | `GuidanceSurface` 的画笔 | 最初用静态 `Pen` 并写死 `0x003D7BFF`（alpha=0） | 线是透明的，等于不画；同时违反"页面不写裸色值"的界面规矩 | 静态只留粗细，颜色每次从 `Themes/Tokens.xaml` 取 |
| D-5 | `GuidanceSurface` 的底色 | 角标底与"背后"提示条用了裸 `Color.FromArgb(...)` | 覆盖层就会变成第二个配色出处，之后调色必然漏改 | 换成令牌色 + 只调 `Opacity`（`Fade`），色值仍只有一个来源 |
| D-6 | `GuidanceOverlay.OnOverlayStateChanged` | 任何非 `Normal` 状态都拉回 `Normal` | 最小化（显示桌面）会被自己顶回来，窗口"按不下去" | 只处理 `Maximized` |
| D-7 | `GuidanceOverlay.ApplyNativeBehaviour` | 原打算直接 `SetWindowLong(..., desired)` 赋值 | 会清掉 WPF 自己设的 `WS_EX_LAYERED` 等位，表现为窗口变不透明整块 | 走 `OverlayWindowStyles.Merge(current, desired)` 按位或，并单独断言"原有位保留" |
| D-8 | `OverlayWindowStyles` 放置位置 | 起初想放在 `App/Overlay/` | 冒烟测试只引用 `Core`，放 App 里就只能上机点，最容易配错的一段反而没断言 | 移到 `Core/Overlay/`，与投影一样离线断言 |

## 3. 实测数字

| 指标 | 数值 | 备注 |
| --- | --- | --- |
| 新增断言 | **45 条全 ok** | `ProjectionAssertions`（冒烟里第 30 组） |
| 正前方 10 米 | X 误差 **0.000px** | 预算 1% 视口宽 = 19.2px |
| 俯仰对准目标 | (960.00, 540.00) | 预算 ±1px，验证了竖直方向公式（眼高 1.6m 参与） |
| 视场左右边界（±30°） | **0.0000 / 1920.0000** | 预算 < 1px |
| 投影↔反投影互逆 | 最大 **4.55e-13px** | 24/24 样本命中地面；预算 1e-6 |
| DPI 缩放 | 322.456 → **403.070 (×1.25) / 483.684 (×1.5)** | 严格成比例（误差 < 1e-9） |
| 跨相机平面折线 | 4 点 → 1 段 3 点，末端 **(960.000, 1080.000)** | 被下方视锥面裁断，贴底边，无横跨整屏假线 |
| 200 点折线投影 | **0.0199ms** | 预算 1ms（200 次取平均，含逐段裁剪） |
| 扩展样式（全开） | **0x080800A0** | TRANS 0x20 + LAYERED 0x80000 + NOACTIVATE 0x8000000 + TOOLWINDOW 0x80 |
| 真实建窗（本机探针） | `exStyle = 0x080800A8`，`captureExcl = True`，无降级 | 0xA0 是目标四位，0x08 是 WPF 自己的 `WS_EX_TOPMOST`——证明"按位或合并"真的保住了既有位 |
| `SetWindowDisplayAffinity(hwnd,0x11)` | 返回 **True**（本机 Windows Server 会话） | API 层面成功，日志写 info；"截图里是否真的看不到"另验（见 §5） |
| 渲染三种状态 | 屏内角标 / 背后提示 / 视口外贴边，连续 15 次喂数据无异常 | 探针放在仓库外的临时目录，不进交付物 |
| 扩展样式（全关） | **0x00080080** | 分层 + 工具窗口恒在 |
| `WDA_EXCLUDEFROMCAPTURE` | **0x11** | 与 wingdi.h 一致；`WdaNone` = 0 |
| 降级原因码 | `capture-affinity-failed:0x57` / `capture-affinity-no-hwnd` | 失败必留痕，且不抛到主程序 |

## 4. 边界确认

- **不改既有行为**：`NavGrid` / `PurePursuit` / `RouteModel` / `Vision.Coordinates` 一行没动；新代码只新增文件，`Core` 里没有任何已有类型被改签名。
- **不新增依赖**：只用 `System.Windows.Media.DrawingContext` 与 `user32.dll` 的三个函数（`GetWindowLong` / `SetWindowLong` / `SetWindowDisplayAffinity`），没有第三方库。
- **不阻塞主线程**：覆盖层没有定时器、没有 `Thread.Sleep`、没有轮询；`GuideShow` 只在数据变化时投影一次并在 UI 线程画一次。
- **失败不静默**：采集隐身失败 → `CaptureExcluded=false` + 原因码写 `%LOCALAPPDATA%\XingYuan\logs\overlay-*.log` + 抛 `Warning` 事件；主题资源缺失 → 记一次"覆盖层找不到主题资源"，不画也不崩。
- **日志目录**与主界面同根（`%LOCALAPPDATA%\XingYuan\`），用户导出诊断包时能一起看到。
- **覆盖层未接线**：本批只交付"可用的窗口 + 纯函数"。目前没有真实路线数据源（P2-C 的分段台账还没跑通），`MainWindow` 一行未改，避免与并行的界面任务抢文件。

## 5. 未验证（真机项，不得当成已完成）

| 项 | 为什么现在验不了 | 交给谁 |
| --- | --- | --- |
| **截图/录像里确实看不到覆盖层** | 需要真游戏窗口 + 对照采集（WGC / 系统截图 / OBS 各一次）。本机试过 GDI BitBlt 的 A/B 对照（背板窗口红/绿 → 覆盖层画线前后 → 关掉 affinity 再抓一次），但**本会话抓到的画面与本进程窗口不同源**（背板明明是纯红，抓回的像素是棕灰），对照组不成立，因此这一步在本环境**不可判定**，不能算通过 | 用户自测：开一次覆盖层，用 Win+Shift+S 与 Worker 的 `CapturePreview` 各截一次，看覆盖层是否消失 |
| **实际帧率影响** | 只有纯数学计时；WPF 分层窗口的合成、`AllowsTransparency` 的额外开销没测 | 真机上用 `--bench-scenes` 那套思路量：开/关覆盖层各跑 30 秒对比 fps 与 `copyMs` |
| **鼠标穿透在真机上真的落到游戏** | 需要真机点击与前台窗口；本环境没有可点的游戏窗口 | 用户自测：覆盖层显示时点地面，看角色是否响应 |
| **与游戏场景的真实对齐** | 相机模型是"地面平面 + 眼高 1.6m"的合成模型；真实游戏的相机 fov、眼高、第三人称偏移都可能不同，`YawDegrees` 从哪读也还没有来源 | 真机标定：取 3 个已知世界点与其屏幕像素反解 fov/眼高，再回填 `CameraPose` |
| 采集隐身对 BitBlt 是否有效 | API 调用在本机返回 True，但 `SetWindowDisplayAffinity` 对不同抓屏路径效果不同（有硬件叠层的机器上 BitBlt 仍可能抓到），而本环境的抓屏对照不可用（见上一条） | 真机各采集模式（WGC / BitBlt）各验一次 |
| 150% DPI 下窗口贴合是否像素级正确 | 需要 150% 缩放的显示器；断言只覆盖投影数学，不覆盖窗口摆放 | 真机 125%/150% 各看一次边界 |

## 6. 后续

- 接线：等 P2-C 的分段台账与 P2-B 的执行器产出真实路线后，由主界面在每次位置更新时调 `GuidanceOverlay.GuideShow(camera, route, target)`（相机来源就是 P2-B 的 `PositionSnapshot` + 朝向读数）；本批不动 `MainWindow`。
- 真机标定出 fov/眼高后，`CameraPose` 只改默认值即可，投影与断言都不用动。
- 若真机帧率受影响，退化路径是把 `GuidanceSurface` 换成一次性 `WriteableBitmap` blit，`ScreenProjection` 与断言仍然复用。

## 7. 收口补充（集成时发现并修掉）

| 编号 | 问题 | 为什么算缺陷 | 修法 |
| --- | --- | --- | --- |
| D-收口-1 | `GuidanceOverlay` 窗口写好了，但没有任何地方 new 它——**功能存在却打不开**，等于没做完 | 评审口径是"用户能不能用上"，不是"类在不在" | `MainWindow.Overlay.cs` 加 `GuidanceOverlayHandle`（创建/关闭收在一处），主窗口 `Ctrl+G` 开关；打开失败只 `Debug.WriteLine` 留痕，不波及主窗口 |

真机项（截图是否确实看不到覆盖层、实际帧率、与游戏画面的对齐误差）仍未验证，见第 5 节。