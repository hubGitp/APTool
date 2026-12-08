# data/map —— 地图数据（本地开发用）

本目录由 `scripts/import-map-data.py` 生成，**不要手改**，改脚本重跑。

## 结构

```
index.json                清单、版本、坐标系统
scenes/<id>.json          场景标定与范围
scenes/<id>.points.json   点位（世界坐标）
scenes/<id>.routes.json   路线（当前为空，待采）
_basemap-internal/        底图
```

## 使用

- 点位只存世界坐标 `{x, z, h}`，不存像素。
- 要画到界面上，用 `scenes/<id>.json` 的 `calibration` 现场投影，公式见 `docs/地图数据结构规范.md`。
- 定位器输出的像素坐标，同样用这套标定逆变换成世界坐标，再和点位比距离。

## 注意

本目录数据来源标注为 `external:`，且 `_basemap-internal/` 内是外部素材。
**只用于本地开发对照，不得进入发布包。** 对外分发前必须替换为 `source: self-survey` 的自采数据。
