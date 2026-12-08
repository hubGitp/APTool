#!/usr/bin/env python3
"""把 data/scenes 下的截图统一导成 Gray8 裸帧，供 C# 侧 --eval-scenes 回放。

裸帧格式：int32 width + int32 height + width*height 个字节（行优先，无 stride padding）。
文件名以 `<folder>__<stem>.gray` 命名，folder 就是场景标签。
"""
import os
import struct
import sys

from PIL import Image

REF_W, REF_H = 1920, 1080


def main(src_root: str, out_dir: str):
    os.makedirs(out_dir, exist_ok=True)
    count = 0
    for label in sorted(os.listdir(src_root)):
        folder = os.path.join(src_root, label)
        if not os.path.isdir(folder):
            continue
        for name in sorted(os.listdir(folder)):
            if not name.lower().endswith((".png", ".jpg", ".jpeg", ".webp")):
                continue
            path = os.path.join(folder, name)
            img = Image.open(path).convert("RGB")
            if img.size != (REF_W, REF_H):
                img = img.resize((REF_W, REF_H), Image.LANCZOS)
            raw = img.convert("L").tobytes()
            out = os.path.join(out_dir, f"{label}__{os.path.splitext(name)[0]}.gray")
            with open(out, "wb") as f:
                f.write(struct.pack("<ii", REF_W, REF_H))
                f.write(raw)
            count += 1
    print(f"gray frames -> {out_dir}: {count}")


if __name__ == "__main__":
    if len(sys.argv) != 3:
        print("usage: dump_gray.py <scenes-root> <out-dir>")
        raise SystemExit(2)
    main(sys.argv[1], sys.argv[2])
