# -*- coding: utf-8 -*-
"""小地图抓图的几何换算（纯函数，不依赖 Windows API）。

原先这套换算写在 navpos3.NavTracker.grab_patch 里，和窗口句柄、GDI 抓图混在一起，
导致“抓图方块算到屏幕外”这类纯算术问题只能靠线上日志反推。
抽到这里之后，tests/test_locator_geometry.py 可以直接断言。

坐标一律是物理像素；客户区左上角来自 GetClientRect + ClientToScreen。
"""

import math

import cv2
import numpy as np

BASE_W = 1920


def confirm_first(prev, fix, frames=3, norm=120.0, min_score=0.50, min_psr=0.50,
                  psr_mid=0.10):
    """首次锁图的连续确认（纯函数）。返回 (新状态, 是否确认)。

    图标密集处小地图相关度只有 ~0.54，低于直锁门槛 0.62，只能靠"连续 N 帧同图同点"
    自证。但 psr（峰值比）这道闸长期是死的：用生产代码路径实测三张真帧只有
    0.164 / 0.163 / 0.126，而门槛写的是 0.50——确认通道从来没生效过。所以 psr 改分档：

    * psr ≥ min_psr（0.50）：照旧，同图同点连续 frames 次才确认。尖锐峰本来就冲得过
      0.62 直锁线，这一档现实中几乎没有帧会走（实测最高 0.164）。
    * psr_mid ≤ psr < min_psr（0.10~0.50）：新放开的确认通道，同样要连续 frames 帧
      同图同点（±norm px，默认 120）+ 分数 ≥ min_score（0.50）才确认。
    * psr < psr_mid（0.10）：拒。菜单/立绘的钝假峰落在这一档，靠帧数堆不出来。

    为什么不干脆把 min_psr 从 0.50 改成 0.10：那样等于把档位信息丢掉，以后想收紧或
    放宽没有抓手；分档把"哪一档放行"写成显式的两个数，改动只动 psr_mid 一个参数。

    psr_mid 定 0.10 的依据（真帧已量，2026-12-06 复核通过）：干净家园 0.164 /
    叠加 36% 图标 0.163 / 云游戏 0.126，都放得进来（0.15 会把云游戏挡在门外）；
    而**菜单/立绘假峰 psr 只有 0.017**（原图 score 0.518、psr 0.017；抹 HUD 后
    0.528 / 0.018，纹理 4469.1，不是黑屏），比真帧低 6~10 倍，离 0.10 还差一截。
    注意它的 score 0.518 已经过了 0.50 分底线——只看分数会误锁，拦住它的只能是 psr。
    样本：tests/assets/minimap/menu_162.png，断言：tests/test_first_confirm.py。
    """
    if not fix:
        return None, False
    score = float(fix.get("score", 0.0) or 0.0)
    psr = float(fix.get("psr", 0.0) or 0.0)
    if score < min_score or psr < psr_mid:
        return None, False
    x, y = float(fix["x"]), float(fix["y"])
    if prev and prev[0] == fix.get("key") and math.hypot(x - prev[1], y - prev[2]) <= norm:
        count = prev[3] + 1
    else:
        count = 1
    return (fix.get("key"), x, y, count), count >= frames


def detect_minimap_disc(img, r_hint, cx_hint=0.0, cy_hint=0.0, tol=0.10,
                        max_dx=150.0, dy_min=-0.35, dy_max=2.4, min_sdrop=8.0,
                        tight_dx=40.0, tight_r=0.06):
    """在标定圆心附近找小地图圆盘，返回 (cx, cy, r)；找不到返回 None。

    云游戏页头、窗口边框会把 HUD 整体下推几十像素，标定 cy 就偏上了——这正是
    分掉 0.5x 相关度的原因。这里在提示点周围取霍夫圆候选，再用「盘内饱和度与
    周围场景有明显落差」复核：小地图压在鲜艳画面上时盘内更灰（实测 +20），压在
    绿地/灰白地面上时几乎一样（实测 −3），所以落差只能当加分项，不能当唯一的门：
    横向几乎正中、半径又几乎相同（页头下推的典型形态）时，落差不够也认。

    多个候选同时成立时按「离提示点最近」选（实测：同帧曾出现 dx=358、落差 8.8 的
    干扰圆，早先只比落差，近处真圆盘会被它顶掉，位置能偏 100px 以上）；只有
    「距离完全相同」这种罕见情况下才让落差够的候选排前面。

    约束是刻意收紧的（半径 ±10%、只许往下 dy_min~dy_max 倍半径、横向 ±max_dx）：
    调用方把标定值当提示点，检测只能在这个窗口里挪，误认也不会把本来正常的
    客户端圆心带偏。认错也锁不了错图——定心错了抓出来的方块匹配不上，分数过不了
    0.62，只会退回「没认出小地图」，调用方 3 秒后自动退回标定值。
    """
    if img is None or getattr(img, "size", 0) == 0 or getattr(img, "ndim", 0) != 3:
        return None
    h, w = img.shape[:2]
    gray = cv2.cvtColor(img, cv2.COLOR_BGR2GRAY)
    sat = cv2.cvtColor(img, cv2.COLOR_BGR2HSV)[:, :, 1]
    r_min = max(12, int(r_hint * (1.0 - tol)))
    r_max = max(r_min + 2, int(r_hint * (1.0 + tol)))
    circles = cv2.HoughCircles(cv2.GaussianBlur(gray, (5, 5), 1.2), cv2.HOUGH_GRADIENT,
                               dp=1.5, minDist=max(40, int(r_hint * 2)),
                               param1=110, param2=45, minRadius=r_min, maxRadius=r_max)
    if circles is None:
        return None
    cands = []                        # (强候选?, 离提示点的距离, x, y, r)
    for x, y, r in np.round(circles[0]).astype(int):
        dy = y - cy_hint
        if abs(x - cx_hint) > max_dx or dy < dy_min * r_hint or dy > dy_max * r_hint:
            continue                      # 页头只会把 HUD 往下推；往上、太远的都不认
        if x - r < 0 or y - r < 0 or x + r >= w or y + r >= h:
            continue                      # 圆盘得完整落在画面里，贴边的多半是别的图
        pad = int(r * 1.45)
        y0, x0 = max(0, y - pad), max(0, x - pad)
        sub = sat[y0:min(h, y + pad), x0:min(w, x + pad)].astype(np.float32)
        gy, gx = np.mgrid[0:sub.shape[0], 0:sub.shape[1]]
        d = np.hypot(gx - (x - x0), gy - (y - y0))
        outer = (d >= r * 1.05) & (d <= r * 1.40)
        if not outer.any():
            continue
        gap = math.hypot(x - cx_hint, y - cy_hint)
        if abs(float(sub[outer].mean()) - float(sub[d <= r * 0.88].mean())) >= min_sdrop:
            cands.append((0, gap, float(x), float(y), float(r)))
        # 退路：横向几乎正中 + 半径几乎相同 + 落在页头下推的区间里，落差不够也认
        elif (abs(x - cx_hint) <= tight_dx and abs(r - r_hint) <= tight_r * r_hint
                and 0.3 * r_hint <= dy <= 1.2 * r_hint):
            cands.append((1, gap, float(x), float(y), float(r)))
    # 位置先验优先：离提示点最近的候选胜出，距离相同时才让落差够的排前面。
    # （早先是 `best or tight`，远处落差大的干扰圆会把近处真圆盘顶掉。）
    return pick_disc_candidate(cands)


def pick_disc_candidate(cands):
    """从霍夫圆候选里挑小地图圆盘，返回 (cx, cy, r)；没有候选返回 None。

    cands 每项是 (是否强候选, 离提示点的距离, x, y, r)：强候选指盘内外饱和度落差
    通过了 min_sdrop，弱候选是「横向正中 + 半径一致 + 页头下推区间」的退路。
    选法：位置先验第一（离标定点最近），距离打平才看落差。这样远处一个落差很大的
    干扰圆（例如地图边缘的高对比 UI 环）不会把近处的真圆盘顶掉。
    """
    if not cands:
        return None
    pick = min(cands, key=lambda c: (c[1], c[0]))
    return pick[2], pick[3], pick[4]


def scale_close(s, calib_scale, tol=0.35):
    """采信前核对缩放比：与该图标的定值差超过 tol 就不认（默认 35%）。

    小地图锁定会给出一个缩放比 s，同图同界面下它应该贴着标定值；差得多说明锁到了
    别的地图区域或别的画面（错图匹配、界面缩放变了），这种位置宁可不给。
    阈值定 35% 而不是更紧：真机上云游戏页面缩放 75% 时正常锁定会给出 s≈0.855，
    对 1.135 差 24.7%，卡 20% 会把正确位置误杀成「没认出」；而错图匹配的偏差是
    成倍的（实测 200 图锁出 s=0.5，对 2.272 差 78%），35% 足够挡住。
    注意标定值是按图分别记的：云游戏地图 200 的 scale 本来就是 2.272，
    拿 1.135 去比会一律判否。
    """
    try:
        s = float(s)
        base = float(calib_scale)
    except (TypeError, ValueError):
        return True                    # 拿不到就不额外拦，行为与改前一致
    if base <= 0:
        return True
    return abs(s - base) <= base * tol


def hunt_center(cr, grab, hint, base_w=BASE_W):
    """按圆盘检测算小地图圆心（基准坐标）。找不到返回 None，调用方保持标定值。

    cr   = 客户区 (left, top, 宽, 高)，物理像素；
    grab = wincap.grab_rect 这类 (x, y, w, h) -> BGR 的抓图函数；
    hint = 标定值 (cx, cy, r)，只当搜索提示，找出来的圆心不受它约束。
    """
    if not cr:
        return None
    cl, ct, ww, wh = cr
    k = ww / float(base_w)
    if k <= 0:
        return None
    img = grab(cl, ct, min(ww, int(base_w * k / 2)), min(wh, int(1080 * k * 0.55)))
    if img is None or getattr(img, "size", 0) == 0:
        return None
    got = detect_minimap_disc(img, hint[2] * k, hint[0] * k, hint[1] * k)
    if not got:
        return None
    return got[0] / k, got[1] / k, got[2] / k


class Box:
    """一次抓图的方块与中间量。

    x, y      : 方块左上角的屏幕坐标
    side      : 方块边长（缩放后的实际像素）
    k         : 客户区宽 / 基准宽（1920）的缩放比
    half_basis: 基准坐标下的半边长（0.86r），用于把标定坐标换算到当前缩放
    """

    __slots__ = ("x", "y", "side", "k", "half_basis")

    def __init__(self, x, y, side, k, half_basis):
        self.x = x
        self.y = y
        self.side = side
        self.k = k
        self.half_basis = half_basis

    def __repr__(self):
        return "Box(x=%d, y=%d, side=%d, k=%.3f)" % (self.x, self.y, self.side, self.k)


def grab_box(cl, ct, ww, wh, cx, cy, r, base_w=BASE_W):
    """算出小地图抓图方块。

    cl, ct, ww, wh : 游戏客户区在屏幕上的位置与尺寸（物理像素）
    cx, cy, r      : 1920x1080 基准坐标下的小地图圆心与半径

    取图范围按圆盘半径 r 换算（半边长 = 0.86r），所以不管窗口多大，
    抓到的都是同一块世界区域，缩放比 s 因此保持不变。
    窗口尺寸不可用或方块过小（<40px，匹配没有意义）时返回 None。
    """
    if ww <= 0 or wh <= 0:
        return None
    k = ww / float(base_w)
    half_basis = int(round(0.86 * r))
    side = int(round(2 * half_basis * k))
    if side < 40:
        return None
    x = int(round(cl + (cx - half_basis) * k))
    y = int(round(ct + (cy - half_basis) * k))
    return Box(x, y, side, k, half_basis)


def in_bounds(x, y, side, bounds):
    """方块是否完整落在 bounds=(left, top, width, height) 内。

    bounds 由调用方给：传 (0, 0, 主屏宽, 主屏高) 就只认主屏，
    传虚拟桌面边界才认整块桌面。函数本身不判断主屏还是副屏。
    """
    bx, by, bw, bh = bounds
    return (x >= bx and y >= by
            and x + side <= bx + bw and y + side <= by + bh)