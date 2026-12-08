#!/usr/bin/env python3
"""场景锚点离线编译器（1-1）。

为什么要有这一步：
- Core 是 net10.0，不带图像解码器，也不该为几张模板去引 OpenCV；
- 运行时只需要「参考 1920×1080 坐标 + 32×18 灰度补丁」，所以把解码、缩放、灰度化全部放在离线。

用法：
    python tools/build_anchors.py --spec anchors_spec.json --out anchors.json
    python tools/build_anchors.py --spec anchors_spec.json --dump-gray D:\\Download\\_gray

spec 结构（每个锚点一行来源）：
[
  {"scene": "World", "name": "minimap", "rect": [24, 24, 260, 160], "source": "D:\\...\\f_052.png", "threshold": 0.72},
  {"scene": "World", "name": "skillwheel", "rect": [1600, 820, 260, 200], "source": "D:\\...\\f_060.png"},
  ...
]

--dump-gray 会把整帧转成 1920×1080 的 Gray8 裸文件（头 8 字节 = 宽高 int32），
供 XingYuan.Tests.Smoke --eval-scenes 在 C# 侧做引导集回放，避免两边各写一套相似度算法。
"""
import argparse
import base64
import json
import os
import re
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
    args = ap.parse_args()

    spec = json.load(open(args.spec, encoding="utf-8"))
    scenes = {}
    dumps = []

    for item in spec:
        rect, img = load_spec_image(item)
        grid = patch_grid(img, rect)
        assert len(grid) == GRID_W * GRID_H

        scene = scenes.setdefault(item["scene"], {
            "id": item["scene"],
            "threshold": item.get("threshold", 0.72),
            "anchors": [],
        })
        # 阈值是场景级的：后出现的显式阈值覆盖前面的。
        # 早先只在第一次创建时取默认值，导致“后加的锚点写了 0.6 但场景还用 0.72”，
        # 明明有 0.65 的命中却被阈值挡掉。
        if item.get("threshold") is not None:
            scene["threshold"] = item["threshold"]
        scene["anchors"].append({
            "name": item["name"],
            "rect": list(rect),
            "gray": base64.b64encode(grid).decode("ascii"),
        })

        if args.dump_gray and not item.get("template"):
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
