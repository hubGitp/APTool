# -*- coding: utf-8 -*-
"""小地图 HUD 抹除：红色导航线、金色图标/家园房子、玩家标记。

原先这段写在 navpos3.clean_hud 里，判据是「整图掩码占比 > 30% 就整帧放弃」。实测
（样本见 tests/assets/minimap/）图标密集帧膨胀后掩码 36.38%，整帧被放弃 → 分数从
0.618 掉到 0.530，越密集越认不出。改成按连通块筛选：

1. 颜色判据照搬（s≥110 且 v≥120 且 色相在 红≤8|≥170 / 金 10~38 两段）——不动，
   所以「会不会误抹」的风险与旧实现完全一致，改的只是「哪些块该抹」；
2. 面积按**膨胀前**的原始连通块算，>900px 的块不抹。大片沙漠/黄昏地形在膨胀前
   本身就是一整块，必然被留下；而 5×5 膨胀粘成一坨的「图标 + 浅色小路」（实测
   1010px、长宽比 1.22）在膨胀前会拆回小块，照抹；
3. 抹除比例 >60% 时原样返回：那是整帧都金黄（过场/纯色 UI），补出来的比不补更假；
4. inpaint radius 4、TELEA，与旧实现一致。

纯函数：不读文件、不碰窗口。单测在 tests/test_hudmask.py。
"""

import cv2
import numpy as np

# 单块面积上限（膨胀前原始连通块，px）：超过就当是地形，留在地上
MAX_BLOCK_AREA = 900
# 抹除比例上限：超过就认为整帧不是"图标叠地图"
MAX_RATIO = 0.60
INPAINT_RADIUS = 4

_DILATE_KERNEL = np.ones((5, 5), np.uint8)


def hud_mask(patch):
    """颜色掩码（未膨胀）：饱和度高、够亮、色相落在红/金两段。"""
    hsv = cv2.cvtColor(patch, cv2.COLOR_BGR2HSV)
    h = hsv[:, :, 0].astype(np.int16)
    s = hsv[:, :, 1].astype(np.int16)
    v = hsv[:, :, 2].astype(np.int16)
    red = (h <= 8) | (h >= 170)          # 导航红线 / 红色标记
    gold = (h >= 10) & (h <= 38)         # 金色图标、箭头、家园房子
    return ((s >= 110) & (v >= 120) & (red | gold)).astype(np.uint8)


def seeds_by_area(mask, max_area=MAX_BLOCK_AREA):
    """留下面积 ≤ max_area 的原始连通块当"要抹的种子"（大块地形不入选）。

    面积必须按膨胀前算：膨胀会把相邻的图标和小路粘成一大块，按膨胀后算就会把整片
    地形一起判成"超大块"而漏抹（也就是旧实现 30% 闸门想躲、却躲错的那个坑）。
    """
    n, lab, st, _ = cv2.connectedComponentsWithStats(mask, 8)
    seed = np.zeros_like(mask)
    for i in range(1, n):
        if int(st[i, cv2.CC_STAT_AREA]) <= max_area:
            seed[lab == i] = 1
    return seed


def clean(patch, max_area=MAX_BLOCK_AREA, max_ratio=MAX_RATIO, radius=INPAINT_RADIUS):
    """抹掉小地图上的 HUD 覆盖物；不该抹时原样返回同一个对象。

    patch 不是图像（None / 抓图失败留下的怪值）时也原样返回：抹除阶段不该抛异常
    把整帧崩掉，调用方按"这一帧没抹"继续走。
    """
    if patch is None or not isinstance(patch, np.ndarray) or patch.size == 0:
        return patch
    m = hud_mask(patch)
    if not m.any():
        return patch
    seed = seeds_by_area(m, max_area)
    if not seed.any():
        return patch
    mask = cv2.dilate(seed, _DILATE_KERNEL, iterations=1)
    if float(mask.mean()) > max_ratio:
        return patch
    return cv2.inpaint(patch, mask, radius, cv2.INPAINT_TELEA)