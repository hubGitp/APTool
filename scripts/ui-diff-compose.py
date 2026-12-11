# -*- coding: utf-8 -*-
"""把设计图与当前实现拼成「设计 ｜ 实现」并排对比图，带 2px 红框与编号。

用法：python ui-diff-compose.py <实现截图目录> <对比图输出目录> <设计图路径> <名称> ...
名称与设计图路径成对出现，实现截图为 <实现截图目录>/实现-<名称>.png。
"""
import os
import sys

from PIL import Image, ImageDraw, ImageFont

DESIGN_CROP = (39, 39, 2439, 1559)   # 设计图 device px，对应窗口 1200x760 layout
PANEL_W, PANEL_H = 1200, 760
GAP, MARGIN, HEADER = 48, 16, 44
# 字体从系统目录推路径（不写死机器绝对路径）
FONT_PATH = os.path.join(os.environ.get("SystemRoot", "C:\\Windows"), "Fonts", "msyh.ttc")

# 编号对应评审文档「页面级差异」表的行：顶栏 / 导航 / 内容区 / 状态栏
REGIONS = [
    ("1", 0.0, 0.0, 1.0, 52 / 760),
    ("2", 0.0, 52 / 760, 196 / 1200, 730 / 760),
    ("3", 196 / 1200, 52 / 760, 1.0, 730 / 760),
    ("4", 0.0, 730 / 760, 1.0, 1.0),
]
RED = (232, 17, 35)


def font(size):
    try:
        return ImageFont.truetype(FONT_PATH, size)
    except Exception:
        return ImageFont.load_default()


def label(draw, xy, text, fnt, fill=(255, 255, 255)):
    x, y = xy
    box = draw.textbbox((x, y), text, font=fnt)
    draw.rectangle((box[0] - 4, box[1] - 2, box[2] + 4, box[3] + 2), fill=RED)
    draw.text((x, y), text, font=fnt, fill=fill)


def badges(img, draw, ox, oy):
    fnt = font(15)
    for num, x0, y0, x1, y1 in REGIONS:
        box = (ox + int(x0 * PANEL_W), oy + int(y0 * PANEL_H),
               ox + int(x1 * PANEL_W) - 1, oy + int(y1 * PANEL_H) - 1)
        draw.rectangle(box, outline=RED, width=2)
        cx = box[0] + 4
        label(draw, (cx, box[1] + 4), num, fnt)


def main():
    impl_dir, out_dir = sys.argv[1], sys.argv[2]
    pairs = sys.argv[3:]
    os.makedirs(out_dir, exist_ok=True)
    total_w = MARGIN * 2 + PANEL_W * 2 + GAP
    total_h = HEADER + PANEL_H + 34
    for i in range(0, len(pairs), 2):
        name, design_path = pairs[i], pairs[i + 1]
        design = Image.open(design_path).convert("RGB").crop(DESIGN_CROP)
        design = design.resize((PANEL_W, PANEL_H), Image.LANCZOS)
        impl_path = os.path.join(impl_dir, "实现-" + name + ".png")
        canvas = Image.new("RGB", (total_w, total_h), (247, 249, 253))
        draw = ImageDraw.Draw(canvas)
        draw.text((MARGIN, 12), name + "：设计图 ｜ 当前实现", font=font(19), fill=(31, 41, 60))
        x_left, x_right, y_top = MARGIN, MARGIN + PANEL_W + GAP, HEADER
        canvas.paste(design, (x_left, y_top))
        if os.path.exists(impl_path):
            impl = Image.open(impl_path).convert("RGB")
            scale = min(PANEL_W / impl.width, PANEL_H / impl.height)
            impl = impl.resize((max(1, round(impl.width * scale)), max(1, round(impl.height * scale))),
                               Image.LANCZOS)
            canvas.paste(impl, (x_right + (PANEL_W - impl.width) // 2,
                                y_top + (PANEL_H - impl.height) // 2))
            note = "当前实现（截图等比缩放进 1200×760 框）"
        else:
            draw.rectangle((x_right, y_top, x_right + PANEL_W, y_top + PANEL_H),
                           fill=(228, 231, 237), outline=(180, 186, 196), width=2)
            draw.text((x_right + 24, y_top + 24), "未取到运行截图：App 未运行",
                      font=font(18), fill=(120, 128, 140))
            note = "未取到运行截图"
        draw.rectangle((x_left, y_top, x_left + PANEL_W, y_top + PANEL_H), outline=RED, width=2)
        badges(canvas, draw, x_left, y_top)
        if os.path.exists(impl_path):
            badges(canvas, draw, x_right, y_top)
        fnt = font(13)
        draw.text((x_left, y_top + PANEL_H + 8), "设计图（2480×1660 裁窗口后缩放）", font=fnt, fill=(90, 98, 112))
        draw.text((x_right, y_top + PANEL_H + 8), note, font=fnt, fill=(90, 98, 112))
        out = os.path.join(out_dir, "对比-" + name + ".png")
        canvas.save(out)
        print("saved " + out)


if __name__ == "__main__":
    main()
