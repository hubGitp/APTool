#!/usr/bin/env python3
"""场景锚点离线编译器（1-1）。

为什么要有这一步：
- Core 是 net10.0，不带图像解码器，也不该为几张模板去引 OpenCV；
- 运行时只需要「参考 1920×1080 坐标 + 32×18 灰度补丁」，所以把解码、缩放、灰度化全部放在离线。

用法：
    python tools/build_anchors.py --spec anchors_spec.json --out anchors.json
    python tools/build_anchors.py --spec anchors_spec.json --dump-gray D:\\Download\\_gray

spec 结构（每个场景一行来源）：
[
  {"scene": "World", "name": "minimap", "rect": [24, 24, 260, 160], "source": "D:\\...\\f_052.png"},
  {"scene": "Dialog", "name": "ctl.skip", "rect": [1690, 880, 150, 56], "synthetic": "ctl.skip", "click": [1765, 908], "threshold": 0.82},
  {"scene": "Dialog", "band": "660,520,600,216,54"}
]

可选字段：
- `threshold`：**锚点级**阈值（运行时就近覆盖场景阈值；不写就用场景阈值）；
- `scene_threshold`：场景级阈值（分类器用，后写覆盖先写）；
- `click`：参考 1920×1080 坐标系下的点击中心（只对控件锚点有意义）；
- `synthetic`：不读图，按名字生成确定性的 32×18 噪声占位补丁（真机帧未到位时的占位，
  真机 ZNCC ≈ 0 → 低于阈值 → 任务空转，绝不误点）；
- `band`：场景级条带 `"x,y,w,h,row"`，供逐行扫描（选项列表用）；
- `source`：场景级来源标记，写进日志便于追溯「这批数据是合成的还是真机的」。

--dump-gray 会把整帧转成 1920×1080 的 Gray8 裸文件（头 8 字节 = 宽高 int32），
供 XingYuan.Tests.Smoke --eval-scenes 在 C# 侧做引导集回放，避免两边各写一套相似度算法。
"""
import argparse
import base64
import json
import os
import random
import re
import zlib
import struct

from PIL import Image

GRID_W, GRID_H = 32, 18
REF_W, REF_H = 1920, 1080


def to_gray(img: Image.Image) -> Image.Image:
    if img.mode in ("RGBA", "LA"):
        bg = Image.new("RGBA", img.size, (0, 0, 0, 255))
        bg.alpha_composite(img.convert("RGBA"))
        img = bg
    return img.convert("RGB").convert("L")


def patch_grid(img: Image.Image, rect) -> bytes:
    """把参考坐标系下的矩形采样成 32×18 的「格尺度梯度幅度」。

    规则必须与 C# 端 SceneAnchorSet.SampleGrid 完全一致：
    先按格点取亮度（33×19 个点），再对相邻格点求 |dx|+|dy|。
    用梯度而不是亮度，是为了让 HUD 的图标/文字主导分数，背景的草地、岩壁、
    夜景亮度差异被高通滤掉——否则同一排图标换背景，ZNCC 会从 1.00 掉到 0.13。
    """
    x, y, w, h = rect
    gray = to_gray(img)
    gw, gh = gray.size
    cw, ch = w / GRID_W, h / GRID_H
    pts = [[0.0] * (GRID_W + 1) for _ in range(GRID_H + 1)]
    for py in range(GRID_H + 1):
        sy = min(max(round(y + py * ch), 0), gh - 1)
        for px in range(GRID_W + 1):
            sx = min(max(round(x + px * cw), 0), gw - 1)
            pts[py][px] = gray.getpixel((sx, sy))

    out = bytearray(GRID_W * GRID_H)
    i = 0
    for gy in range(GRID_H):
        for gx in range(GRID_W):
            mag = abs(pts[gy][gx + 1] - pts[gy][gx]) + abs(pts[gy + 1][gx] - pts[gy][gx])
            out[i] = min(255, int(round(mag)))
            i += 1
    return bytes(out)


def synthetic_grid(name: str) -> bytes:
    """合成占位补丁：同名字永远是同一张 32×18 噪声图。

    为什么要有它：真机截图还没取到时，数据契约与状态机得先立起来。噪声补丁在真机上
    与真实按钮的 ZNCC ≈ 0，必然低于阈值 → 任务空转（fail-closed），绝不会点错地方；
    真机帧到位后把 spec 里的 `synthetic` 换成 `source`+`rect` 重新生成即可，C# 侧不用改。
    """
    rnd = random.Random(zlib.crc32(name.encode("utf-8")) & 0xFFFFFFFF)
    return bytes(rnd.randrange(0, 256) for _ in range(GRID_W * GRID_H))


def normalize(path: str) -> Image.Image:
    """整屏截图统一缩放到 1920×1080 参考系（4K 截图靠这一步降到参考坐标）。"""
    img = Image.open(path).convert("RGB")
    if img.size != (REF_W, REF_H):
        img = img.resize((REF_W, REF_H), Image.LANCZOS)
    return img


def load_spec_image(item):
    """返回 (参考坐标系下的矩形, 用于取样的图像)。

    两种来源：
    - `source` + `rect`：整屏截图，按 1920×1080 参考坐标裁；
    - `template`：已经是裁好的小图，坐标从 OK-AP 文件名尾部 `_<x>_<y>.png` 解析，
      用于只有模板、没有整屏的类别（Home / Dialog / Combat 的开关控件）。
    """
    if item.get("template"):
        path = item["template"]
        img = Image.open(path).convert("RGB")
        if item.get("offset") is not None:
            x, y = item["offset"]
        else:
            m = re.search(r"_(\d+)_(\d+)\.png$", os.path.basename(path))
            if not m:
                raise ValueError(f"模板文件名里没有坐标: {path}")
            x, y = int(m.group(1)), int(m.group(2))
        return (x, y, img.size[0], img.size[1]), img

    return tuple(item["rect"]), normalize(item["source"])


def dump_gray(img: Image.Image, out_path: str):
    raw = to_gray(img).tobytes()
    with open(out_path, "wb") as f:
        f.write(struct.pack("<ii", REF_W, REF_H))
        f.write(raw)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--spec", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--dump-gray", default=None, help="把每张图导出成 Gray8 裸帧，供 C# 回放")
    ap.add_argument("--merge", action="store_true", help="保留 --out 里已有的场景，只覆盖本次 spec 里的锚点")
    args = ap.parse_args()

    spec = json.load(open(args.spec, encoding="utf-8"))
    scenes = {}
    dumps = []

    # 合并模式：1-1 的 7 个场景来自多轮真机取样（原始 spec 未入库），重生成时不能把它们冲掉。
    # 本期新增的 Dialog 场景则完全由 tools/anchors_spec_dialog.json 生成，仍然做到「可复现」。
    if args.merge and os.path.exists(args.out):
        previous = json.load(open(args.out, encoding="utf-8"))
        for s in previous.get("scenes", []):
            kept = {"id": s["id"], "threshold": s.get("threshold", 0.72), "anchors": list(s.get("anchors", []))}
            for key in ("band", "source"):
                if key in s:
                    kept[key] = s[key]
            scenes[s["id"]] = kept

    for item in spec:
        scene = scenes.setdefault(item["scene"], {
            "id": item["scene"],
            "threshold": item.get("scene_threshold", 0.72),
            "anchors": [],
        })
        if item.get("band") is not None:
            scene["band"] = item["band"]
        if item.get("source") is not None:
            scene["source"] = item["source"]
        if item.get("scene_threshold") is not None:
            scene["threshold"] = item["scene_threshold"]

        # 只带场景级元信息（band/source）的条目没有 name，到这里就结束。
        if item.get("name") is None:
            continue

        if item.get("synthetic"):
            rect = tuple(item["rect"])
            grid = synthetic_grid(item["synthetic"])
        else:
            rect, img = load_spec_image(item)
            grid = patch_grid(img, rect)
        assert len(grid) == GRID_W * GRID_H

        anchor = {
            "name": item["name"],
            "rect": list(rect),
            "gray": base64.b64encode(grid).decode("ascii"),
        }
        # 阈值默认留在场景级（分类器只有一个阈值）；锚点级阈值只给「要点的控件」用，
        # 它们比页面指纹严得多——点错一下的代价比少点一下大。
        if item.get("click") is not None:
            anchor["click"] = [int(v) for v in item["click"]]
        if item.get("threshold") is not None:
            anchor["threshold"] = item["threshold"]

        # 同名锚点后写覆盖前写：合并模式下给已有场景换数据不必先删锚点。
        scene["anchors"] = [a for a in scene["anchors"] if a["name"] != item["name"]]
        scene["anchors"].append(anchor)

        if args.dump_gray and not item.get("template") and not item.get("synthetic"):
            dumps.append((img, item["source"]))

    payload = {"version": 1, "grid": [GRID_W, GRID_H], "scenes": list(scenes.values())}
    with open(args.out, "w", encoding="utf-8") as f:
        json.dump(payload, f, ensure_ascii=False, separators=(",", ":"))

    print(f"anchors -> {args.out}: {len(spec)} anchors / {len(scenes)} scenes")
    for s in scenes.values():
        print(f"  {s['id']:<10} {len(s['anchors'])} anchors  thr={s['threshold']}")

    if args.dump_gray:
        os.makedirs(args.dump_gray, exist_ok=True)
        for img, src in dumps:
            label = os.path.basename(os.path.dirname(src))
            stem = os.path.splitext(os.path.basename(src))[0]
            out = os.path.join(args.dump_gray, f"{label}__{stem}.gray")
            dump_gray(img, out)
        print(f"gray frames -> {args.dump_gray}: {len(dumps)}")


if __name__ == "__main__":
    main()
