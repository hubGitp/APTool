#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
把外部地图数据编译成 APTool 自有地图数据结构。

输入：
  artifacts/nga-map/map_data.json     —— 点位/场景原始数据
  artifacts/nga-map/index.html        —— 内嵌 base64 底图（仅本地对照用）

输出：
  data/map/index.json                 —— 清单与版本
  data/map/scenes/<id>.json           —— 场景标定与范围
  data/map/scenes/<id>.points.json    —— 点位（世界坐标）
  data/map/scenes/<id>.routes.json    —— 路线（本次为空，待采）
  data/map/_basemap-internal/         —— 底图，禁止随发布包分发

设计原则：
  1. 点位只存世界坐标，不存像素；像素永远由标定现算。
  2. 高度字段叫 h，不叫 y（y 留给图像纵轴，避免混用）。
  3. 每个点带 state / lastVerified / source / confidence，支持版本迭代。
  4. uid 由源 id 确定性派生，重跑不会漂移。
"""
import base64
import json
import os
import re
import sys
import datetime

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SRC_JSON = os.path.join(ROOT, "artifacts", "nga-map", "map_data.json")
SRC_HTML = os.path.join(ROOT, "artifacts", "nga-map", "index.html")
OUT_DIR = os.path.join(ROOT, "data", "map")
BM_DIR = os.path.join(OUT_DIR, "_basemap-internal")

SCHEMA = "aptool.map/1"
GAME = "azurpromilia"

# 源数据一级分类 -> 我们的 kind
KIND_MAP = {
    "chest": "chest",
    "puzzle": "puzzle",
    "kibo": "kibo",
    "landmark": "landmark",
}

# 需要单独标记出来的二级类（其余保留原名）
LAYER_CELL = 12.0   # 平面聚合网格（世界单位）
LAYER_GAP = 30.0    # 同格内高度差超过此值才判为叠层


def rot_apply(u0, v0, rot):
    r = int(rot) % 360
    if r == 0:
        return u0, v0
    if r == 180:
        return 1.0 - u0, 1.0 - v0
    if r == 90:
        return v0, 1.0 - u0
    if r == 270:
        return 1.0 - v0, u0
    raise ValueError("unsupported rotation: %r" % (rot,))


def world_to_uv(cal, x, z):
    """世界坐标 -> 归一化图像坐标。公式已用源数据 u/v 反向验证，误差 <0.02%。"""
    u0 = 0.5 + (float(x) - cal["origin"]["x"]) / cal["span"]["x"]
    v0 = 0.5 - (float(z) - cal["origin"]["z"]) / cal["span"]["z"]
    return rot_apply(u0, v0, cal["rotation"])


def derive_uid(src_id, scene):
    prefix = "%s_" % scene
    tail = src_id[len(prefix):] if src_id.startswith(prefix) else src_id
    return "ap:%s:%s" % (scene, tail)


def build_point(m, scene):
    src_id = m["id"]
    return {
        "uid": derive_uid(src_id, scene),
        "srcId": src_id,
        "kind": KIND_MAP.get(m.get("cat"), m.get("cat")),
        "sub": m.get("sub"),
        "name": m.get("name"),
        "pos": {
            "x": round(float(m["x"]), 2),
            "z": round(float(m["z"]), 2),
            "h": round(float(m["y"]), 2),   # 源数据 y = 高度
        },
        "layer": 0,
        "layerSource": "auto",
        "area": m.get("area") or None,
        "note": m.get("desc") or None,
        "icon": m.get("icon") or None,
        "pets": m.get("pets") or None,
        "elems": m.get("elems") or None,
        "source": "external:nga-offline",
        "confidence": 1.0,
        "state": "active",
        "firstSeen": None,
        "lastVerified": None,
    }


def assign_layers(points):
    """平面聚合，同格高度差超过阈值才分层，层号按高度升序。"""
    cells = {}
    for p in points:
        k = (round(p["pos"]["x"] / LAYER_CELL), round(p["pos"]["z"] / LAYER_CELL))
        cells.setdefault(k, []).append(p)

    stacked_cells = 0
    stacked_points = 0
    for g in cells.values():
        if len(g) < 2:
            continue
        hs = [p["pos"]["h"] for p in g]
        if max(hs) - min(hs) <= LAYER_GAP:
            continue
        g.sort(key=lambda p: p["pos"]["h"])
        for i, p in enumerate(g):
            p["layer"] = i
            p["layerSource"] = "auto:height-rank"
        stacked_cells += 1
        stacked_points += len(g)
    return stacked_cells, stacked_points


def extract_basemaps(html_path, out_dir):
    if not os.path.exists(html_path):
        return {}
    with open(html_path, "r", encoding="utf-8", errors="replace") as f:
        t = f.read()
    i = t.find("window.AZUR_ASSETS")
    if i < 0:
        return {}
    j = t.find("{", i)
    end = t.find("</script>", j)
    if end < 0:
        return {}
    blob = t[j:end].strip().rstrip(";").strip()
    assets = json.loads(blob)

    os.makedirs(out_dir, exist_ok=True)
    written = {}
    for path, uri in assets.items():
        mm = re.match(r"^maps/(map_\d+\.(?:jpg|png|webp))$", path)
        if not mm:
            continue
        _, _, b64 = uri.partition(",")
        raw = base64.b64decode(b64)
        fn = mm.group(1)
        with open(os.path.join(out_dir, fn), "wb") as f:
            f.write(raw)
        written[path] = {"file": fn, "bytes": len(raw)}
    return written


def main():
    if not os.path.exists(SRC_JSON):
        print("source not found: %s" % SRC_JSON)
        return 1
    with open(SRC_JSON, "r", encoding="utf-8") as f:
        src = json.load(f)

    os.makedirs(os.path.join(OUT_DIR, "scenes"), exist_ok=True)
    basemaps = extract_basemaps(SRC_HTML, BM_DIR)

    now = datetime.datetime.now().replace(microsecond=0).isoformat()
    scenes_index = []
    total_points = 0
    all_uids = set()
    dup_uids = 0

    for s in src["scenes"]:
        sid = s["id"]
        cal = {
            "imageSize": int(s["imgSize"]),
            "origin": {"x": float(s["offset"][0]), "z": float(s["offset"][1])},
            "span": {"x": float(s["sceneSize"][0]), "z": float(s["sceneSize"][1])},
            "rotation": int(s["rot"]),
        }

        points = [build_point(m, sid) for m in s["markers"]]
        for p in points:
            if p["uid"] in all_uids:
                dup_uids += 1
            all_uids.add(p["uid"])

        stacked_cells, stacked_points = assign_layers(points)

        xs = [p["pos"]["x"] for p in points]
        zs = [p["pos"]["z"] for p in points]
        hs = [p["pos"]["h"] for p in points]
        bounds = {
            "x": [round(min(xs), 1), round(max(xs), 1)],
            "z": [round(min(zs), 1), round(max(zs), 1)],
            "h": [round(min(hs), 1), round(max(hs), 1)],
        }

        # 校验：用标定把世界坐标算回 uv，与源 u/v 对比
        max_err = 0.0
        for m, p in zip(s["markers"], points):
            u, v = world_to_uv(cal, p["pos"]["x"], p["pos"]["z"])
            max_err = max(max_err, abs(u - float(m["u"])), abs(v - float(m["v"])))

        counts = {}
        for p in points:
            counts[p["kind"]] = counts.get(p["kind"], 0) + 1

        scene_meta = {
            "id": sid,
            "name": s.get("name"),
            "calibration": cal,
            "bounds": bounds,
            "basemap": {
                "display": "_basemap-internal/%s" % os.path.basename(s.get("map", "")),
                "match": "_basemap-internal/%s" % os.path.basename(s.get("map", "")),
                "internalOnly": True,
            },
            "counts": {"points": len(points), "byKind": counts},
            "quality": {
                "stackedCells": stacked_cells,
                "stackedPoints": stacked_points,
                "calibrationRoundTripError": round(max_err, 8),
            },
        }

        with open(os.path.join(OUT_DIR, "scenes", "%s.json" % sid), "w", encoding="utf-8") as f:
            json.dump(scene_meta, f, ensure_ascii=False, indent=2)

        with open(os.path.join(OUT_DIR, "scenes", "%s.points.json" % sid), "w", encoding="utf-8") as f:
            json.dump(points, f, ensure_ascii=False, indent=1)

        with open(os.path.join(OUT_DIR, "scenes", "%s.routes.json" % sid), "w", encoding="utf-8") as f:
            json.dump([], f, ensure_ascii=False, indent=2)

        scenes_index.append({
            "id": sid,
            "name": s.get("name"),
            "meta": "scenes/%s.json" % sid,
            "points": "scenes/%s.points.json" % sid,
            "routes": "scenes/%s.routes.json" % sid,
            "counts": {"points": len(points), "byKind": counts},
        })
        total_points += len(points)

        print("scene %-4s %-6s points=%-5d stacked=%d/%d  uvErr=%.8f" %
              (sid, s.get("name"), len(points), stacked_cells, stacked_points, max_err))

    index = {
        "schema": SCHEMA,
        "game": GAME,
        "gameVersion": src.get("gameVersion"),
        "generatedAt": now,
        "coordinateSystem": {
            "plane": ["x", "z"],
            "height": "h",
            "unit": "world",
            "note": "点位只存世界坐标；像素由 scenes/<id>.calibration 现算，底图可替换。",
        },
        "source": {
            "name": "external:nga-offline-map",
            "gameVersion": src.get("gameVersion"),
            "internalOnly": True,
            "note": "外部数据集，仅本地开发对照；对外分发前须自行重建点位。",
        },
        "scenes": scenes_index,
        "totals": {"points": total_points, "scenes": len(scenes_index)},
        "basemaps": basemaps,
        "issues": {"duplicateUids": dup_uids},
    }
    with open(os.path.join(OUT_DIR, "index.json"), "w", encoding="utf-8") as f:
        json.dump(index, f, ensure_ascii=False, indent=2)

    print("\noutput : %s" % OUT_DIR)
    print("points : %d in %d scenes" % (total_points, len(scenes_index)))
    print("uids   : %d unique, %d duplicate" % (len(all_uids), dup_uids))
    print("basemaps extracted: %d" % len(basemaps))
    return 0


if __name__ == "__main__":
    sys.exit(main())
