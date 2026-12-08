# -*- coding: utf-8 -*-
"""定位精度离线基准（无需游戏/无需 Windows：wincap 已 stub，本机装 cv2+numpy 即可跑）。

用真实地图合成已知位置的"小地图片段"（含噪声/亮度抖动/模糊，模拟屏幕抓取），
走 locate_local 完整匹配链路，量出恢复位置与真值的误差——量化"亚像素插值 + 中心约定修正"
两项优化的实际收益。用法：

    python nav3_bench_acc.py            # 4 张地图各测 60 个随机位置
"""
import sys, os, types, math

HERE = os.path.dirname(os.path.abspath(__file__))

# stub 掉 Windows 抓图模块（离线基准不需要抓屏）
fake = types.ModuleType("wincap")
fake.find_window = lambda *a, **k: None
fake.client_rect = lambda *a, **k: None
fake.screen_size = lambda: (1920, 1080)
fake.window_alive = lambda *a, **k: False
fake.looks_like_game = lambda *a, **k: False
fake.visible_at = lambda *a, **k: True
sys.modules["wincap"] = fake

import numpy as np
import cv2
import navpos3

MAPS = os.path.join(os.path.dirname(HERE), "maps")
SIDE = 162          # 小地图取图边长（标定值）
RNG = np.random.RandomState(42)


def synth_patch(map_img, X, Y, s, noise=2.0, blur=True):
    """按 warpAffine 把地图以缩放 s 渲染成 SIDE×SIDE，玩家 (X,Y) 落在正中心，再加采集噪声。"""
    M = np.float32([[1.0 / s, 0, (SIDE - 1) / 2.0 - X / s],
                    [0, 1.0 / s, (SIDE - 1) / 2.0 - Y / s]])
    p = cv2.warpAffine(map_img, M, (SIDE, SIDE), flags=cv2.INTER_LINEAR,
                       borderMode=cv2.BORDER_REPLICATE)
    if blur:
        p = cv2.GaussianBlur(p, (3, 3), 0)
    if noise > 0:
        p = p.astype(np.float32) + RNG.normal(0, noise, p.shape).astype(np.float32)
    a = RNG.uniform(0.95, 1.05)          # 亮度/对比轻微抖动（模拟昼夜/渲染差异）
    b = RNG.uniform(-8, 8)
    p = np.clip(p * a + b, 0, 255).astype(np.uint8)
    return p


def run_test(key, s, n=60, pad=20):
    map_img = cv2.imdecode(np.fromfile(os.path.join(MAPS, "%s.jpg" % key), dtype=np.uint8),
                           cv2.IMREAD_COLOR)
    H, W = map_img.shape[:2]
    loc = navpos3.Locator(feat="hp")
    loc.key, loc.s = key, s
    errs, scores = [], []
    skips = 0
    for i in range(n):
        X = float(round(RNG.uniform(150, W - 150), 2))
        Y = float(round(RNG.uniform(150, H - 150), 2))
        # 种子 = 真值附近偏 ±6px（模拟上一帧定位残留误差）
        loc.x, loc.y = X + RNG.uniform(-6, 6), Y + RNG.uniform(-6, 6)
        patch = synth_patch(map_img, X, Y, s)
        fix = loc.locate_local(patch, pad)
        if fix is None or fix["score"] < 0.30:
            skips += 1
            continue
        e = math.hypot(fix["x"] - X, fix["y"] - Y)
        if e > 1.0:
            print("  OUTLIER err=%.2f score=%.3f at (%.1f, %.1f)" % (e, fix["score"], X, Y))
        errs.append(e)
        scores.append(fix["score"])
    e = np.array(errs)
    sc = np.array(scores)
    print("map=%s n=%d skipped(low-score)=%d" % (key, n, skips))
    print("score: mean %.3f min %.3f" % (sc.mean(), sc.min()))
    print("err px: mean %.3f | median %.3f | p90 %.3f | max %.3f" %
          (e.mean(), np.median(e), np.percentile(e, 90), e.max()))
    print("err<0.5px: %.0f%%   err<0.3px: %.0f%%" %
          (100 * (e < 0.5).mean(), 100 * (e < 0.3).mean()))


if __name__ == "__main__":
    for key in ("100", "101", "200", "701"):
        s = navpos3.CALIB["maps"].get(key, {}).get("scale", 1.135)
        run_test(key, s)
