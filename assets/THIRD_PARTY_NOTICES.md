# 第三方资产与运行时声明

本目录（`assets/`）下的文件不是本项目原创代码/数据，来源与许可如下。
发布或对外分发前请逐条确认，尤其是「许可未核实」的部分。

## 1. `assets/locator/`（项目方自有定位器脚本，9 个文件）

- 来源：项目方确认，来自本人另一个项目，不是第三方资产；本项目使用的是自己的代码。
- 文件：`navpos3.py`、`wincap.py`、`geometry.py`、`hudmask.py`、`autocenter.py`、`pilot.py`、
  `nav3_bench_acc.py`、`启动定位器.cmd`、`停止定位器.cmd`。
- 本项目对 `navpos3.py` 做了**最小补丁**（不改动定位算法）：
  - 新增 `--post-url`：推送地址由 App 决定，不再写死 `127.0.0.1:17777`；
  - 新增 `--data-dir`：`lastpos.json` / `lastfail.png` / `nav3.csv` 写到用户数据目录，安装目录保持只读；
  - 单实例锁名与端口绑定（`Global\AzurPromiliaLocator_<port>`），避免与旧定位器互相抢锁。
- 许可：**项目方自有代码，无需外部再分发授权**；是否开源、采用何种许可证由项目方自行决定。
  仅需继续遵守其依赖项（CPython / numpy / OpenCV）的许可证，见第 3 节。

## 2. `assets/maps/`（地图底图、点位、路线数据，约 46.9 MB）

- 来源：`vendor/APbetterTool_src/APbetterTool--v1.2.2/maps/`，数据内容未做任何修改。
- 内容：`meta.json`、4 张地图整图（`match/`）、瓦片（`tiles/`）、点位 JSON、`routes.json`、
  `categories.json`、`places.json`、`difficulty.json`、图标（`icons/`）。
- 许可：**未核实**，且底图/图标可能源自游戏本体素材，权利归属游戏方。
  vendor 自带文档也明确写着「若要公开托管或商业分发底图、图标、原站路线，应先核实素材许可」。
- 运行时只读本目录，不读 `vendor/`。

## 3. 内置 Python 运行时（`assets/python/`，由脚本生成，默认不入库）

由 `scripts/prepare-locator.ps1` 下载并安装，发布时复制为发布目录的 `python/`：

| 组件 | 版本 | 许可 |
| --- | --- | --- |
| CPython（embeddable amd64） | 3.11.x | PSF License |
| numpy | 1.26.4 | BSD-3-Clause |
| opencv-python-headless | 4.9.0.80 | Apache-2.0 |

`get-pip.py` / pip 只在准备阶段使用，不随包分发。

## 4. 待办

- [ ] 确认 `assets/maps` 的再分发许可（联系素素地图作者或权利方；底图/图标还涉及游戏本体素材）。
- [ ] 许可确认后，把对应许可全文补充进本文件。
- [x] 确认 `assets/locator` 为项目方自有代码，不属于第三方再分发范围。
