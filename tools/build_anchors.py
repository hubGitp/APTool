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
    """把参考坐标系下的矩形裁出来，缩到 32×18 灰度。"""
    x, y, w, h = rect
    patch = to_gray(img.crop((x, y, x + w, y + h)))
    return patch.resize((GRID_W, GRID_H), Image.LANCZOS).tobytes()


def normalize(path: str) -> Image.Image:
    img = Image.open(path)
    if img.size != (REF_W, REF_H):
        img = img.resize((REF_W, REF_H), Image.LANCZOS)
    return img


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
        src = item["source"]
        img = normalize(src)
        grid = patch_grid(img, item["rect"])
        assert len(grid) == GRID_W * GRID_H

        scene = scenes.setdefault(item["scene"], {
            "id": item["scene"],
            "threshold": item.get("threshold", 0.72),
            "anchors": [],
        })
        scene["anchors"].append({
            "name": item["name"],
            "rect": item["rect"],
            "gray": base64.b64encode(grid).decode("ascii"),
        })

        if args.dump_gray:
            dumps.append((img, src))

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
