# 地图数据（2-1 / 2-2）

这里放"手测绘 → 规范化产物"的中间物。规则很简单：**原始测绘只增不改，纠错写在修正表里**。

## 目录

```
data/map/
  raw/<mapId>/            人工测绘的原始数据（一个图一个目录）
    map.json              图元信息：{ "map": "<mapId>", "name": "...", "source": "self-survey" }
    points.json           { "points":  [ { "id", "kind", "x", "z", "label"? } ] }
    teleports.json        { "teleports": [ { "id", "pointId", "x", "z", "name"? } ] }
    regions.json          { "regions": [ { "id", "kind", "polygon": [[x,z], ...] } ] }
    navmesh.json          { "navmesh": [ { "id", "kind", "polygon": [[x,z], ...] } ] }
  corrections/<mapId>.json  修正表（可选）
  <mapId>.json             规范化产物（由命令生成，不要手改）
  manifest.json            产物清单：源文件哈希 + 产物哈希 + 各项计数
```

`kind` 取值：

- 点位：`waypoint` / `resource` / `chest` / `boss` / `poi`
- 面片：`walkable` / `road` / `water` / `obstacle` / `combat` / `safe`

坐标一律 `x`（东正）与 `z`（北正）两个分量，单位米，与游戏内小地图坐标同源。

## 修正表

```json
{
  "schema": 1,
  "map": "starter-plain",
  "remove": ["p-chest-a"],
  "adjust": [{ "id": "p-iron", "dx": 2.5, "dz": -1.0 }],
  "add": [{ "id": "p-new", "kind": "poi", "x": 12.5, "z": 8.0, "label": "补录点" }]
}
```

执行顺序固定为 删 → 挪 → 加。指向不存在的点位会直接报 `correction-unknown-id`，重复加同 id 报 `correction-duplicate-add`——宁可报错，也不要悄悄产出一张错的图。

## 命令

```powershell
# 导入：读 raw/ 与 corrections/，写 <mapId>.json 与 manifest.json
dotnet run --project tests\XingYuan.Tests.Smoke -c Release -- --map-import

# 自检：产物与清单对不上就报 package-drift
dotnet run --project tests\XingYuan.Tests.Smoke -c Release -- --map-verify

# 换目录跑
dotnet run --project tests\XingYuan.Tests.Smoke -c Release -- --map-import --map-raw <源目录> --map-out <输出目录>
```

## 当前样例

`raw/starter-plain` 是**结构完整的样例**（6 个点位、1 个传送点、3 个区域、1 块行走面片），用来验证流水线与断言，不是真实游戏数据。
真实数据请按上面的格式自测绘后放进来；`manifest.json` 会记住每个源文件的哈希，换过数据忘了重导会被 `--map-verify` 抓出来。