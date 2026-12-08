# -*- coding: utf-8 -*-
"""定位器 v3 —— 用小地图模板匹配跟随玩家位置。

标定得到的常数（1920x1080 基准坐标）：
    小地图圆盘   cx=145.0 cy=123.0 r=94.0      （多帧方差 0，固定）
    取图方形     side=162，有效半径 80（避开圆环描边与暗角）
    缩放比       s = 地图像素 / 小地图像素 ≈ 1.135（4096 图幅）

工作方式：
    1. 只抓小地图那一小块（屏幕 DC BitBlt，约 16ms，整屏要约 100~190ms）；
    2. 在上一位置的 ±pad 范围内按固定缩放做归一化互相关；
    3. 分数/跳变阈值筛掉误匹配，连续两帧一致才采信；
    4. 丢帧过多则退回"全区粗搜"重新锁定。

命令行：
    --once            定位一次并打印耗时
    --bench           在同一位置比较几种特征/参数的分数
    --no-post         不向悬浮窗推送
    --record DIR      把每帧小地图 patch 存盘（离线分析用）
    --seed map,x,y    指定起始位置
"""
import argparse
import collections
import http.client
import json
import math
import os
import sys
import time
import urllib.parse

# ---- 内存：必须在 import numpy / cv2 之前设置 ----
# numpy 捆绑的 OpenBLAS 默认按 CPU 核数开工作线程，每个线程的私有栈是 32MB，
# 16 核机器上光这批线程就吃掉约 480MB 私有提交——而本脚本的热点是 OpenCV 模板匹配，
# 根本不做矩阵乘法，这些线程纯属白占。压到 1 之后实测私有内存从 ~538MB 降到 ~60MB。
for _v in ("OPENBLAS_NUM_THREADS", "OMP_NUM_THREADS", "MKL_NUM_THREADS", "NUMEXPR_NUM_THREADS"):
    os.environ.setdefault(_v, "1")

import ctypes

import cv2
import numpy as np

# OpenCV 自己的线程池也压一下：单帧匹配区域很小，多线程收益有限，线程栈反而占内存
try:
    cv2.setNumThreads(2)
except Exception:
    pass

HERE = os.path.dirname(os.path.abspath(__file__))
_MUTEX = None
# 运行期写入目录（lastpos.json / lastfail.png / nav3.csv）。默认脚本目录，
# 由 --data-dir 改成用户数据目录，保证安装目录只读（Program Files 下也能跑）。
DATA_DIR = HERE


def single_instance(name="Global\\AzurPromiliaLocator"):
    """单实例锁：悬浮窗每次重启都可能再拉起一个定位器，没有锁就会越积越多。"""
    global _MUTEX
    try:
        k32 = ctypes.windll.kernel32
        _MUTEX = k32.CreateMutexW(None, False, name)
        if k32.GetLastError() == 183:      # ERROR_ALREADY_EXISTS
            return False
        return True
    except Exception:
        return True
ROOT = os.path.dirname(HERE)
MAPS = os.path.join(ROOT, "maps")
LASTPOS_PATH = os.path.join(HERE, "lastpos.json")


def _map_meta():
    try:
        with open(os.path.join(MAPS, "meta.json"), encoding="utf-8") as fp:
            return json.load(fp)
    except Exception:
        return {}


def _match_path(key):
    """P1：优先 meta.match.file；缺失时回退 file / <key>.jpg 旧数据。"""
    entry = (_map_meta().get(str(key)) or {})
    candidates = []
    mf = (entry.get("match") or {}).get("file")
    if mf:
        candidates.append(mf)
    f = entry.get("file")
    if f:
        candidates.append(f)
    candidates.append("%s.jpg" % key)
    for rel in candidates:
        p = os.path.join(MAPS, str(rel).replace("/", os.sep))
        if os.path.exists(p):
            return p
    return os.path.join(MAPS, "%s.jpg" % key)


def map_version(key):
    """底图版本：P1 用 match hash；旧数据包回退文件大小 + mtime。"""
    entry = (_map_meta().get(str(key)) or {})
    mf = entry.get("match") or {}
    if mf.get("hash"):
        return "match:%s" % mf["hash"]
    try:
        st = os.stat(_match_path(key))
        return "%d-%d" % (st.st_size, st.st_mtime_ns)
    except OSError:
        return ""
sys.path.insert(0, HERE)

import wincap  # noqa: E402
import geometry  # noqa: E402  纯几何换算，单测在 tests/test_locator_geometry.py
import hudmask  # noqa: E402  HUD 抹除判据（颜色 + 膨胀前面积），单测在 tests/test_hudmask.py
import autocenter  # noqa: E402  圆心的自动定心（时机/自检/回退）

clean_hud = hudmask.clean     # 兼容旧调用点/快测的 monkeypatch，实现已搬进 hudmask.py
# ---------------------------------------------------------------- 标定常数
BASE_W, BASE_H = 1920, 1080
# 小地图可见性采样点（相对圆心/半径）：圆心、四向、四角。
# 只查圆心会漏掉“窄浮窗只盖住一角但已污染匹配”的情况。
VIS_POINTS = ((0.0, 0.0), (-0.7, 0.0), (0.7, 0.0),
              (0.0, -0.7), (0.0, 0.7),
              (-0.7, -0.7), (0.7, -0.7), (-0.7, 0.7), (0.7, 0.7))
CALIB = {
    "mini": {"cx": 145.0, "cy": 123.0, "r": 94.0, "side": 162, "inner": 80.0},
    "maps": {
        "100": {"size": 4096, "scale": 1.135},
        "101": {"size": 4096, "scale": 1.135},
        "200": {"size": 2048, "scale": 2.272},
        "701": {"size": 4096, "scale": 1.135},
    },
}
CALIB_PATH = os.path.join(HERE, "nav3_calib.json")
# 最近一次失败的抓图（界面用来判断“窗口选错了”还是“画面没认出小地图”）
FAIL_FRAME_NAME = "lastfail.png"
FAIL_FRAME_PATH = os.path.join(HERE, FAIL_FRAME_NAME)


def apply_data_dir(data_dir):
    """把运行期写入文件（lastpos.json / lastfail.png / nav3.csv）改到 data_dir。

    失败（目录不可写等）时保持脚本目录不变，只打印一行，不影响定位。
    """
    global DATA_DIR, LASTPOS_PATH, FAIL_FRAME_PATH
    if not data_dir:
        return
    try:
        os.makedirs(data_dir, exist_ok=True)
    except Exception as e:
        print("data-dir 不可用，继续写脚本目录：%s" % e, file=sys.stderr, flush=True)
        return
    DATA_DIR = data_dir
    LASTPOS_PATH = os.path.join(data_dir, "lastpos.json")
    FAIL_FRAME_PATH = os.path.join(data_dir, FAIL_FRAME_NAME)


def lock_name_for_port(port):
    """单实例锁名与推送端口绑定。

    不同端口（App 端口回退、多开）互不抢锁，也不会和旧版定位器的固定锁名互相踢掉。
    """
    try:
        port = int(port)
    except Exception:
        port = 17777
    return "Global\\AzurPromiliaLocator_%d" % port


def load_calib():
    global CALIB, HP_S1, HP_S2
    if os.path.exists(CALIB_PATH):
        try:
            with open(CALIB_PATH, "r", encoding="utf-8") as f:
                d = json.load(f)
            for k, v in d.items():
                if isinstance(v, dict) and isinstance(CALIB.get(k), dict):
                    CALIB[k].update(v)
                else:
                    CALIB[k] = v
            ft = CALIB.get("feature") or {}
            HP_S1 = float(ft.get("sigma1", HP_S1))
            HP_S2 = float(ft.get("sigma2", HP_S2))
        except Exception as e:
            print("calib load fail:", e, file=sys.stderr)


def thr(name, default):
    try:
        return float(CALIB.get("thresholds", {}).get(name, default))
    except Exception:
        return default


# ---------------------------------------------------------------- 特征
def road_mask_u8(bgr, s=1.0):
    """路面/浅色地形掩膜：色相偏黄、亮度高、饱和度中低。"""
    hsv = cv2.cvtColor(bgr, cv2.COLOR_BGR2HSV)
    h, s_, v = hsv[:, :, 0].astype(np.int16), hsv[:, :, 1].astype(np.int16), hsv[:, :, 2].astype(np.int16)
    m = ((h >= 8) & (h <= 45) & (v >= 120) & (s_ <= 150)).astype(np.uint8) * 255
    return cv2.morphologyEx(m, cv2.MORPH_CLOSE, np.ones((3, 3), np.uint8))


def gray_feat_u8(bgr, s=1.0):
    g = cv2.cvtColor(bgr, cv2.COLOR_BGR2GRAY)
    return cv2.createCLAHE(3.0, (8, 8)).apply(g)


def edge_feat_u8(bgr, s=1.0):
    g = cv2.cvtColor(bgr, cv2.COLOR_BGR2GRAY)
    g = cv2.GaussianBlur(g, (3, 3), 0)
    return cv2.Canny(g, 40, 110)


def hp_feat_u8(bgr, s=1.0):
    """带通（DoG）：去全局亮度/色偏，只留中频纹理，对昼夜变化最稳。

    σ1/σ2 以"小地图像素"为单位；地图侧按 s 放大，保证两边频段一致。
    返回值是 uint8，CCOEFF_NORMED 会自减均值，+128 偏移无影响。

    4096² 图如果整张转 float32，会同时存在 g / blur / h / clip 多份 64MB 临时量，
    实测峰值可到 300MB 以上。这里按 512 行条带处理，条带上下留 3σ 余量，
    DoG 是局部算子，拼接后与整图结果一致，峰值降到约 1/6。
    """
    g = cv2.cvtColor(bgr, cv2.COLOR_BGR2GRAY)
    H, W = g.shape[:2]
    sig1 = max(0.8, HP_S1 * s)
    sig2 = max(0.3, HP_S2 * s)
    margin = int(math.ceil(3.0 * max(sig1, sig2))) + 2
    out = np.empty((H, W), np.uint8)
    strip = 512
    for y0 in range(0, H, strip):
        y1 = min(H, y0 + strip)
        a = max(0, y0 - margin)
        b = min(H, y1 + margin)
        sub = g[a:b].astype(np.float32)
        h = sub - cv2.GaussianBlur(sub, (0, 0), sig1)
        h = cv2.GaussianBlur(h, (0, 0), sig2)
        o = np.clip(h * 4.0 + 128.0, 0, 255).astype(np.uint8)
        out[y0:y1] = o[y0 - a:y1 - a]
    return out


HP_S1, HP_S2 = 5.0, 1.8


FEATURES = {"hp": hp_feat_u8, "road": road_mask_u8, "gray": gray_feat_u8, "edge": edge_feat_u8}


def patch_feat(name, patch):
    """小地图侧的 feature：hp 用 s=1（即"以小地图像素为单位"的 σ1=6 σ2=1.8）。"""
    return FEATURES[name](patch, 1.0)


def patch_texture(patch):
    """P2：用 Laplacian 方差估小地图纹理能量，低纹理时单独放宽阈值。"""
    if patch is None or patch.size == 0:
        return 0.0
    gray = cv2.cvtColor(patch, cv2.COLOR_BGR2GRAY)
    return float(cv2.Laplacian(gray, cv2.CV_32F).var())


def disc_mask(side, inner, soft=2.5):
    yy, xx = np.mgrid[0:side, 0:side].astype(np.float32)
    c = (side - 1) / 2.0
    d = np.sqrt((xx - c) ** 2 + (yy - c) ** 2)
    return np.clip((inner - d) / soft, 0, 1).astype(np.float32)


# ---------------------------------------------------------------- 小地图几何自愈
# 说明：不靠"找圆环"来自愈——夜里圆环很暗，而圆内道路的强边缘反而更容易被当成圆，
# 实测会把 (145,123,94) 误改成 (136,111,64)。改用**匹配分数**当判据：几何对了分数才会高。


# ---------------------------------------------------------------- 地图特征金字塔
class MapSet:
    """一张地图只缓存一套 hp 特征金字塔，缩放由匹配侧重采样完成。

    原先 hp 特征按 s 重建：同一张 4096 图在 11 个缩放上就是 11 套不同特征，
    每套约 21MB，16 套上限会到 800MB 量级。但 hp 的 DoG 频率与 s 近似等价，
    只要底图按标定 s 建一次特征，匹配时把 patch 特征按目标 s 重采样即可。
    这样一张图常驻约 21MB，两张图（当前图 + 换图过渡）约 42MB。

    s 参数保留是为了兼容旧调用点；它不再参与缓存键，也不再重建特征。
    """

    MAX_SETS = 2
    MAX_GRAY = 4

    def __init__(self, feat="hp"):
        self.feat = feat
        self.full = {}
        self.pyramid = collections.OrderedDict()
        # identify 用的灰度粗层：只保留 512px 左右的一层，不建整套金字塔。
        self.gray = collections.OrderedDict()

    def key_path(self, key):
        return _match_path(key)

    def image(self, key):
        if key not in self.full:
            p = self.key_path(key)
            im = cv2.imdecode(np.fromfile(p, dtype=np.uint8), cv2.IMREAD_COLOR)
            if im is None:
                return None
            self.full[key] = im
        return self.full[key]

    def pyramid_for(self, key, feat=None, s=None):
        feat = feat or self.feat
        ck = (key, feat)
        if ck not in self.pyramid:
            im = self.image(key)
            if im is None:
                return None
            # hp 频率按标定 s 固定；其他特征对 s 不敏感，按 1.0 建。
            base = float(CALIB["maps"].get(key, {}).get("scale", 1.135))
            f = FEATURES[feat](im, base if feat == "hp" else 1.0)
            lv = {1.0: f}
            for lvl in (0.5, 0.25):
                lv[lvl] = cv2.resize(f, None, fx=lvl, fy=lvl, interpolation=cv2.INTER_AREA)
            self.pyramid[ck] = lv
            while len(self.pyramid) > self.MAX_SETS:
                self.pyramid.popitem(last=False)
            # 底图（4096² 彩色）只在建特征时用得到，用完就丢。
            self.full.pop(key, None)
        else:
            self.pyramid.move_to_end(ck)
        return self.pyramid[ck]

    def gray_level(self, key, level):
        """按需建一层灰度粗图（identify 用），不保留 1.0/0.5 全分辨率层。"""
        level = round(float(level), 3)
        ck = (key, level)
        if ck not in self.gray:
            im = self.image(key)
            if im is None:
                return None
            f = FEATURES["gray"](im, 1.0)
            self.gray[ck] = cv2.resize(
                f, None, fx=level, fy=level, interpolation=cv2.INTER_AREA)
            while len(self.gray) > self.MAX_GRAY:
                self.gray.popitem(last=False)
            self.full.pop(key, None)
        else:
            self.gray.move_to_end(ck)
        return self.gray[ck]


# ---------------------------------------------------------------- 匹配
def _subpixel_peak(res, ml):
    """抛物线亚像素插值：NCC 响应面在整像素峰值附近近似抛物线，
    用峰值及其 x/y 方向相邻两点拟合顶点，把匹配结果的整像素量化误差
    （±0.5 地图像素）压到 ±0.1px 量级——玩家箭头位置的小幅抖动主要来自这里。
    响应面在峰值处必须为正（负分说明本就没匹配上，不插值）；边界列/行缺邻点时跳过。
    """
    H, W = res.shape[:2]
    px, py = float(ml[0]), float(ml[1])
    c = float(res[ml[1], ml[0]])
    if c > 0.0:
        if 0 < ml[0] < W - 1:
            l = float(res[ml[1], ml[0] - 1])
            r = float(res[ml[1], ml[0] + 1])
            den = 2.0 * (l - 2.0 * c + r)
            if abs(den) > 1e-9:
                off = (l - r) / den
                if -0.5 <= off <= 0.5:
                    px += off
        if 0 < ml[1] < H - 1:
            l = float(res[ml[1] - 1, ml[0]])
            r = float(res[ml[1] + 1, ml[0]])
            den = 2.0 * (l - 2.0 * c + r)
            if abs(den) > 1e-9:
                off = (l - r) / den
                if -0.5 <= off <= 0.5:
                    py += off
    return px, py


def _ncc(roi_f32, tpl_f32, mask_f32):
    """掩膜外的像素用模板均值填充，再做 CCOEFF_NORMED；峰值位置带亚像素插值。

    P2：同时返回峰值比 psr = 主峰 - 主峰邻域外的次峰。重复纹理/菜单假峰
    往往主峰分数不低，但附近还有同样高的第二峰；只看 score 会把它们放进来。
    """
    mean = float(tpl_f32.mean())
    t = tpl_f32 * mask_f32 + mean * (1.0 - mask_f32)
    res = cv2.matchTemplate(roi_f32, t, cv2.TM_CCOEFF_NORMED)
    _, mx, _, ml = cv2.minMaxLoc(res)
    px, py = _subpixel_peak(res, ml)
    # 只挖掉主峰自身的一小块（约模板短边的 35%），次峰取邻域外的最高值。
    # 不整块模板宽度挖：目标在局部搜索里本身只移动几个像素，挖太大容易把
    # 真正的次峰也挖掉，psr 会虚高。
    r = max(3, int(round(min(t.shape[1], t.shape[0]) * 0.35)))
    x0 = max(0, ml[0] - r)
    x1 = min(res.shape[1], ml[0] + r + 1)
    y0 = max(0, ml[1] - r)
    y1 = min(res.shape[0], ml[1] + r + 1)
    masked = res.copy()
    masked[y0:y1, x0:x1] = -1.0
    _, best2, _, _ = cv2.minMaxLoc(masked)
    psr = float(mx) - float(best2)
    return float(mx), px, py, t.shape[1], t.shape[0], psr


def match_region(level_u8, patch_f32, mask_f32, s, level, pad_px, gx=None, gy=None):
    """在 level_u8 上按缩放 s*level 匹配。gx/gy 给定时只搜 ±pad_px（全分辨率像素）范围。

    地图边缘：玩家贴到图幅边界时，小地图有一部分落在图外，模板会越界。
    这里不再把搜索窗口夹进图像，而是越界部分用边缘复制补齐，
    否则模板在边缘只能贴边滑，分数会断崖式下跌，表现为“贴边就识别不到”。
    """
    sl = s * level
    pw = int(round(patch_f32.shape[1] * sl))
    ph = int(round(patch_f32.shape[0] * sl))
    if pw < 16 or ph < 16:
        return None
    tpl = cv2.resize(patch_f32, (pw, ph), interpolation=cv2.INTER_AREA)
    msk = cv2.resize(mask_f32, (pw, ph), interpolation=cv2.INTER_AREA)
    H, W = level_u8.shape
    if pw >= W or ph >= H:
        return None
    if gx is None:
        # 允许模板中心贴到图幅边界（左右各留半个模板的越界空间）
        x0, x1 = -pw // 2, W + pw // 2
        y0, y1 = -ph // 2, H + ph // 2
    else:
        r = int(round(pad_px * level))
        x0 = int(round(gx * level)) - pw // 2 - r
        y0 = int(round(gy * level)) - ph // 2 - r
        x1 = x0 + pw + 2 * r
        y1 = y0 + ph + 2 * r
    if x1 - x0 < pw or y1 - y0 < ph:
        return None

    # 取搜索区，越界部分用边缘复制填充（只补很窄的边条，代价可以忽略）
    sy0, sy1 = max(0, y0), min(H, y1)
    sx0, sx1 = max(0, x0), min(W, x1)
    roi = level_u8[sy0:sy1, sx0:sx1]
    if sy0 != y0 or sy1 != y1 or sx0 != x0 or sx1 != x1:
        roi = cv2.copyMakeBorder(
            roi, sy0 - y0, y1 - sy1, sx0 - x0, x1 - sx1, cv2.BORDER_REPLICATE)
    roi = roi.astype(np.float32)
    sc, mx_, my_, tw, th, psr = _ncc(roi, tpl, msk)
    # 模板内容中心取 (tw/2 - 0.5) 而非 tw/2：resize 按像素中心对齐（(u+0.5)*scale-0.5），
    # 162px patch 的内容中心（索引 80.5）重采样后落在 tw/2-0.5，不是 tw/2。
    # 原先用 tw/2 会给每次定位叠加恒定的 +0.5px 偏差（两轴合计 ~0.7px 系统误差）。
    cx = (x0 + mx_ + tw / 2.0 - 0.5) / level
    cy = (y0 + my_ + th / 2.0 - 0.5) / level
    # 贴边时中心可能被推到图幅外，夹回地图范围内
    cx = min(max(cx, 0.0), W / level)
    cy = min(max(cy, 0.0), H / level)
    return sc, cx, cy, psr


# ---------------------------------------------------------------- 定位器
class Locator:
    def __init__(self, feat="hp", post_url=None, record=None, proc=None, proc_explicit=False):
        load_calib()
        mi = CALIB["mini"]
        self.cx = float(mi["cx"])
        self.cy = float(mi["cy"])
        self.r = float(mi["r"])
        self.side = int(mi["side"])
        self.inner = float(mi["inner"])
        self.mask = disc_mask(self.side, self.inner)
        self.geo_fail = 0
        self.maps = MapSet(feat)
        self.feat = feat
        self.proc = proc
        # 用户手动指定过窗口（--proc + --manual）：复检时只比进程名，不再强求落在
        # 游戏进程白名单里（云游戏跑在 chrome.exe 里、客户端改名/加壳时白名单必然判否）
        self.proc_explicit = bool(proc) and bool(proc_explicit)
        self.last_patch = None     # 最近一帧抓图：失败上报时另存为 lastfail.png 给界面看
        self.hwnd = wincap.find_window(proc)
        self.post_url = post_url
        self.post_host = None
        self.post_port = None
        self.post_path = None
        self.http_conn = None      # keep-alive 持久连接：25fps 推送不再每帧 TCP 握手
        if post_url:
            try:
                u = urllib.parse.urlsplit(post_url)
                self.post_host = u.hostname or "127.0.0.1"
                self.post_port = u.port or 80
                self.post_path = u.path or "/position"
            except Exception:
                self.post_url = None
        self.record = record
        self.record_n = 0
        self.key = None
        self.x = None
        self.y = None
        self.s = None
        self.score = 0.0
        self.psr = 0.0
        self.texture = 0.0
        self.state = "idle"
        self.last_grab_why = ""
        self.seed_fresh = False
        self.last_ok_t = self.hwnd_check = 0.0
        self.calib = (self.cx, self.cy, self.r)   # 标定值：自动定心只许在它附近挪，不许被自己带跑
        self.centerer = autocenter.Centering(self.calib)   # 定心的时机/自检/回退全在 autocenter 里
        self.last_scale_bad = None                # 缩放比被判否的最后一组值，避免重复刷日志
        self._lastpos_at = 0.0
        self.enable_lastpos = True
        # 小地图中心标记是否存在：被菜单/大地图盖住时该标记消失，
        # 用它作为“这一帧不是小地图”的兜底门控（窗口被遮挡另有屏幕坐标检查）。
        self.hud_ok = True
        self.hud_miss = 0
        self.hud_seen = 0
        self.hud_gate = True
        self.occluded_until, self.miss = 0.0, 0
        self.pending, self.pending_count = None, 0          # (x, y) 待确认的跳变
        self.first = None                                   # 首次锁图连续确认 (key,x,y,n)
        self.hist = collections.deque(maxlen=8)
        self.track = collections.deque(maxlen=260)
        self.facing = 0.0
        self.face_speed = 0.0
        self.facing_locked = False
        # 相机朝向：从玩家箭头读，站桩转视角也能跟（运动方向只在走动时有效）
        self.face_arrow = None
        self.face_arrow_conf = 0.0
        self.face_arrow_miss = 0
        self.arrow_outlier = 0
        self.last_scale_check = 0.0
        self.reacquire_after = 0.0
        self.fps_ema = 0.0
        self.stat = collections.deque(maxlen=200)
        if record:
            os.makedirs(record, exist_ok=True)

    # -------------------------------------------------- 抓图
    def grab_patch(self, geo=None):
        """抓小地图方块，归一化到 side×side（默认 162）：取图范围按圆盘半径换算（半边长 0.86r）。"""
        self.last_grab_why = ""
        self.last_patch = None
        now = time.time()
        # 圆心的自检与回退交给 autocenter：锁上图就重置计时，试过圆心 10 秒仍锁不上就退回
        center = self.centerer.begin(now, locked=self.key is not None, has_pos=self.x is not None)
        if center != (self.cx, self.cy, self.r):
            self.cx, self.cy, self.r = center
        if self.hwnd is None:
            self.hwnd = wincap.find_window(self.proc)
            if self.hwnd is None:
                self.last_grab_why = "window"
                return None
        if time.time() >= self.hwnd_check:
            self.hwnd_check = time.time() + 3.0
            if not wincap.game_window_ok(self.hwnd, self.proc if self.proc_explicit else None):
                print("drop window ok=False hwnd=%s proc=%s explicit=%s title=%r" % (
                    self.hwnd, self.proc, self.proc_explicit, wincap._title_of(self.hwnd)),
                    flush=True)
                self.hwnd, self.last_grab_why = None, "window"
                return None
        cr = wincap.client_rect(self.hwnd)
        if cr is None or cr[2] <= 0 or cr[3] <= 0:
            # 窗口句柄失效（游戏中途关闭/重开），重置后重试查找
            print("drop window bad client hwnd=%s cr=%s" % (self.hwnd, cr), flush=True)
            self.hwnd = None
            self.last_grab_why = "client"
            return None
        cl, ct, ww, wh = cr
        if geo is None and self.key is None:
            # 圆盘自动定心：页头/窗口模式会把小地图整体下推，nav3_calib.json 里 auto_center 写 0 可关掉
            got = self.centerer.maybe(now, cr, wincap.grab_rect, geometry.hunt_center,
                                      thr("auto_center", 1) > 0)
            if got:
                self.cx, self.cy, self.r = got
        cx, cy, r = geo if geo else (self.cx, self.cy, self.r)
        box = geometry.grab_box(cl, ct, ww, wh, cx, cy, r, base_w=BASE_W)
        if box is None or box.side < int(thr("min_patch_side", 100)):
            self.last_grab_why = "small"
            return None
        k = box.k
        half_basis = box.half_basis                     # r=94 → 81（和标定时 side=162 一致）
        x_n, y_n, side_n = box.x, box.y, box.side
        # 边界用游戏窗口客户区矩形：抓图范围本来就由客户区推出，这里只挡异常标定，不挡副屏（含负坐标）
        if not geometry.in_bounds(x_n, y_n, side_n, (cl, ct, ww, wh)):
            self.last_grab_why = "offscreen"
            return None
        # 抓图前先看屏幕坐标上小地图是否真的属于游戏窗口：
        # 被别的窗口盖住时 BitBlt 会抓到覆盖物，匹配仍可能给出高分假位置。
        for fx, fy in VIS_POINTS:
            px, py = int(round(cl + (cx + fx * r) * k)), int(round(ct + (cy + fy * r) * k))
            if not wincap.visible_at(self.hwnd, px, py):
                self.last_grab_why = "covered"
                return None
        # 9 点采样之外再做一次矩形+z-order 检查：点击穿透的浮窗可能让
        # WindowFromPoint 返回游戏窗口，但视觉上仍盖住小地图。
        if not wincap.visible_rect(self.hwnd, x_n, y_n, side_n, side_n):
            self.last_grab_why = "covered"
            return None
        raw = wincap.grab_rect(x_n, y_n, side_n, side_n)
        if raw is None:
            self.last_grab_why = "bitblt"
            return None
        if side_n != self.side:
            raw = cv2.resize(raw, (self.side, self.side), interpolation=cv2.INTER_AREA)
        self.last_patch = raw
        return raw

    # -------------------------------------------------- 粗定位（全区）
    MAP_KEYS = ("100", "101", "200", "701")

    def warm_coarse(self):
        """启动时预建 4 张图的 512px 灰度粗层（约 1MB / 0.3s）。

        冷启动 identify 的第一笔开销是解码 4 张 4096 图并建 gray 粗层；
        把它挪到“等游戏窗口”的空档里，首次定位少 0.3s。
        """
        for key in self.MAP_KEYS:
            size = int(CALIB["maps"].get(key, {}).get("size", 4096))
            self.maps.gray_level(key, 0.125 if size >= 4096 else 0.25)

    def narrow_scales(self):
        s0 = self.s or 1.135
        return [round(s0 + 0.01 * k, 3) for k in range(-5, 6)]

    @staticmethod
    def wide_scales():
        """保底用的大范围缩放搜索（尺度过粗时特征频率不匹配，只当最后手段）。"""
        return [round(0.25 + 0.15 * i, 2) for i in range(17)]

    def identify(self, patch, s_min=0.50, s_max=2.50, n=13):
        """尺度无关识别：用 gray 粗层在 4 张图 × 尺度上找“是哪张图、多大、在哪”。

        hp 特征的 σ 是按缩放比定的，换图时不知道新图的 s，所以先用无关特征识别，
        再用 hp 在候选 s 上精修。这里把搜索层降到 4096 图的 0.125（512px）或
        2048 图的 0.25（512px）。

        第一段只测每张图标定 s 的 ±8%（9 个尺度），正常情况下 36 次 512px 匹配
        约 0.2s；分数不够（骑乘缩放突变/新图未标定）才回退到 0.50–2.50 的
        13 个几何尺度全扫。夏露露村标定的 s=0.57 因此不再落在 0.65 下限之外。
        """
        pf = patch_feat("gray", patch)

        def level_of(key):
            size = int(CALIB["maps"].get(key, {}).get("size", 4096))
            return 0.125 if size >= 4096 else 0.25

        def eval_pairs(pairs):
            cands = []
            for key, s in pairs:
                lvl = level_of(key)
                lv = self.maps.gray_level(key, lvl)
                if lv is None:
                    continue
                r = match_region(lv, pf, self.mask, s, lvl, 0)
                if r is not None:
                    cands.append((r[0], key, s, r[1], r[2], r[3]))
            return self._identify_result(cands)

        hint = []
        for key in self.MAP_KEYS:
            base = float(CALIB["maps"].get(key, {}).get("scale", 1.135))
            for k in range(-4, 5):
                hint.append((key, round(base * (1.0 + 0.02 * k), 3)))
        best = eval_pairs(hint)
        if best is not None and best["score"] >= 0.45:
            base = float(CALIB["maps"].get(best["key"], {}).get("scale", 1.135))
            # 峰值落在标定 s 的边缘、分数又不高，说明缩放可能已经超出标定域
            # （骑乘/活动关卡），回退全范围，避免 refine 在错误 s 上收敛。
            edge = abs(best["s"] - base) >= base * 0.079
            if (not edge) or best["score"] >= 0.65:
                return best

        scales = [
            round(s_min * ((s_max / s_min) ** (k / float(max(1, n - 1)))), 3)
            for k in range(n)
        ]
        return eval_pairs([(key, s) for key in self.MAP_KEYS for s in scales])

    @staticmethod
    def _identify_result(cands):
        if not cands:
            return None
        cands.sort(key=lambda c: c[0], reverse=True)
        best = cands[0]
        second = cands[1] if len(cands) > 1 else None
        margin = (best[0] - second[0]) if second is not None else 1.0
        sc, key, s, x, y, psr = best
        return dict(score=float(sc), key=key, s=float(s), x=float(x), y=float(y),
                    psr=float(psr), margin=float(margin), ambiguous=bool(margin < 0.02))

    def refine_hp(self, patch, key, s, x, y, pad=60, ds=0.02, n=5):
        """在识别结果附近，用 hp 特征把位置和缩放比精修到全分辨率。

        粗修在 0.5 层做 2n+1 个缩放，最后一次在 1.0 层做单点精修；
        patch 特征只算一次，match_region 内部按 s 重采样，不再为每个 s 重建地图金字塔。
        """
        pyr = self.maps.pyramid_for(key)
        if pyr is None:
            return None
        hp = patch_feat("hp", patch)
        best = None
        for k in range(-n, n + 1):
            s2 = round(s * (1 + ds * k), 3)
            r = match_region(pyr[0.5], hp, self.mask, s2, 0.5, 40, x, y)
            if r and (best is None or r[0] > best[0]):
                best = (r[0], s2, r[1], r[2])
        if best is None:
            return None
        r = match_region(pyr[1.0], hp, self.mask, best[1], 1.0, 12, best[2], best[3])
        if r:
            best = (r[0], best[1], r[1], r[2], r[3])
        return dict(key=key, x=float(best[2]), y=float(best[3]), s=float(best[1]),
                    score=float(best[0]), psr=float(best[4]) if len(best) > 4 else 0.0)

    def locate_global(self, patch, keys, scales=None, lvl=0.25):
        if scales is None:
            s0 = self.s or 1.135
            scales = [round(s0 + 0.01 * k, 3) for k in range(-5, 6)]
        pf = patch_feat(self.feat, patch)
        best = None
        for key in keys:
            pyr = self.maps.pyramid_for(key)
            if pyr is None:
                continue
            lv = pyr[lvl]
            for s in scales:
                r = match_region(lv, pf, self.mask, s, lvl, 0)
                if r is None:
                    continue
                sc, x, y, psr = r
                if best is None or sc > best[0]:
                    best = (sc, key, s, x, y, psr)
        if best is None:
            return None
        sc, key, s, x, y, psr = best
        pyr = self.maps.pyramid_for(key)
        # 全分辨率精修：位置 + 缩放比都要重算（0.25 层的缩放估计有偏）
        best2 = None
        for s2 in [round(s + 0.01 * k, 3) for k in range(-4, 5)]:
            r = match_region(pyr[1.0], pf, self.mask, s2, 1.0, 40, x, y)
            if r is None:
                continue
            if best2 is None or r[0] > best2[0]:
                best2 = (r[0], s2, r[1], r[2], r[3])
        if best2:
            sc, s, x, y, psr = best2
        return dict(key=key, x=float(x), y=float(y), s=float(s), score=float(sc),
                    psr=float(psr))

    # -------------------------------------------------- 局部跟踪
    def locate_local(self, patch, pad, scales=None):
        pf = patch_feat(self.feat, patch)
        if scales is None:
            scales = [self.s]
        best = None
        for s in scales:
            pyr = self.maps.pyramid_for(self.key, s=s)
            if pyr is None:
                continue
            r = match_region(pyr[0.5], pf, self.mask, s, 0.5, pad, self.x, self.y)
            if r is None:
                continue
            sc, x, y, psr = r
            if best is None or sc > best[0]:
                best = (sc, s, x, y, psr)
        if best is None:
            return None
        sc, s, x, y, psr = best
        pyr = self.maps.pyramid_for(self.key, s=s)
        r = match_region(pyr[1.0], pf, self.mask, s, 1.0, 12, x, y)
        if r:
            sc, x, y, psr = r
        return dict(key=self.key, x=float(x), y=float(y), s=float(s), score=float(sc),
                    psr=float(psr))

    # -------------------------------------------------- 重新锁定
    def reacquire(self, patch):
        """重新锁定：① 当前图当前缩放且 psr 可信 ② 尺度无关识别（换图/缩放突变）③ 保底大范围。"""
        thr_re = thr("min_score_reacquire", 0.62)
        if self.key:
            s0 = self.s or CALIB["maps"].get(self.key, {}).get("scale", 1.135)
            fix = self.locate_global(patch, [self.key],
                                     [round(s0 + 0.01 * k, 3) for k in range(-5, 6)])
            if fix and fix["score"] >= thr_re and float(fix.get("psr", 0.0) or 0.0) >= thr("min_psr_reacquire", 0.03):
                return fix
        cand = self.identify(patch)
        if cand and cand["score"] >= 0.40:
            fix = self.refine_hp(patch, cand["key"], cand["s"], cand["x"], cand["y"])
            if fix and fix["score"] >= 0.45:
                return fix
        if cand and cand["score"] >= 0.25:
            # 有“像某张图”的候选但分数低：交给 step 的 weak 分支退避，
            # 不再跑 0.25–2.65 的全范围大搜（实测单帧 2–6s，是 weak p90 的主要原因）。
            return dict(key=cand["key"], x=cand["x"], y=cand["y"],
                        s=cand["s"], score=cand["score"],
                        psr=float(cand.get("psr", 0.0) or 0.0))
        return None

    # -------------------------------------------------- 缩放比跟踪
    def recalib_scale(self, patch, pad=14):
        """骑乘/换场景时小地图缩放可能变；用当前 hp 特征在 0.5 层重估 s。

        原先用 gray 1.0 层（16MB）做 11 次全分辨率匹配，每次约 30ms；
        0.5 层只有 4MB，模板和搜索窗都减半，代价降到几毫秒。
        """
        if self.x is None or not self.key:
            return
        pf = patch_feat(self.feat, patch)
        pyr = self.maps.pyramid_for(self.key)
        if pyr is None:
            return
        best = None
        for s in [round(self.s + 0.01 * k, 3) for k in range(-5, 6)]:
            r = match_region(pyr[0.5], pf, self.mask, s, 0.5, pad, self.x, self.y)
            if r and (best is None or r[0] > best[0]):
                best = (r[0], s, r[1], r[2])
        if not best or best[0] < 0.30 or abs(best[1] - self.s) < 1e-6:
            return
        cur = match_region(pyr[0.5], pf, self.mask, self.s, 0.5, pad, self.x, self.y)
        if cur is None or best[0] > cur[0] + 0.01:
            self.s = best[1]

    @staticmethod
    def patch_blank(patch):
        """黑屏/过场/纯色画面：hp 特征会变成常数，NCC 会给出 1.0 的假峰值，必须挡掉。"""
        g = cv2.cvtColor(patch, cv2.COLOR_BGR2GRAY)
        return float(g.std()) < 4.0 or float(g.mean()) < 4.0

    # -------------------------------------------------- 几何自愈（用匹配分数当判据）
    def try_geometries(self):
        """分辨率/宽高比/窗口大小变了导致一直搜不到时，试几种 HUD 缩放假设。

        已知的两种可能：HUD 按**宽度**等比缩放（16:9 下的标定值，也就是当前存的值），
        或按**高度**缩放（换宽高比时才会不同）。以匹配分数高者为准，而不是去硬找圆环。
        """
        cr = wincap.client_rect(self.hwnd) if self.hwnd else None
        if cr is None:
            return None
        _, _, ww, wh = cr
        if ww <= 0 or wh <= 0:
            return None
        f = (wh / 1080.0) / (ww / 1920.0)      # 高度缩放 / 宽度缩放
        cands = [(self.cx, self.cy, self.r)]
        if abs(f - 1.0) > 0.03:
            cands.append((self.cx * f, self.cy * f, self.r * f))
        best = None
        for geo in cands:
            p = self.grab_patch(geo)
            if p is None or self.patch_blank(p):
                continue
            fix = self.reacquire(hudmask.clean(p))
            if fix is None:
                continue
            print("geom trial (%.0f,%.0f,r%.0f) -> score %.3f"
                  % (geo[0], geo[1], geo[2], fix["score"]), flush=True)
            if best is None or fix["score"] > best[0]:
                best = (fix["score"], geo, fix)
        if best is None or best[0] < thr("min_score_reacquire", 0.62):
            return None
        self.cx, self.cy, self.r = best[1]
        return best[2]

    # -------------------------------------------------- 单帧
    def occluded_info(self, reason):
        """窗口被挡/小地图不可见时返回的占位结果：不抓图、不匹配、不推送。"""
        self.state = "occluded"
        return dict(t=time.time(), grab_ms=0.0, match_ms=0.0, total_ms=0.0,
                    ok=False, why="occluded:" + reason, state=self.state)

    def step(self, force_global=False, pad_extra=0.0, patch=None):
        t0 = time.time()
        if patch is None:
            patch = self.grab_patch()
        tgrab = (time.time() - t0) * 1000
        info = dict(t=time.time(), grab_ms=tgrab, match_ms=0.0, total_ms=0.0, state="idle")
        if patch is None:
            self.state = ("no_client" if self.last_grab_why in ("window", "client")
                          else "occluded")
            info.update(ok=False, why="grab:" + (self.last_grab_why or "unknown"),
                        state=self.state)
            return info
        if self.record:
            p = os.path.join(self.record, "%06d.png" % self.record_n)
            cv2.imencode(".png", patch)[1].tofile(p)
            self.record_n += 1
        if self.patch_blank(patch):
            # 过场/黑屏：不匹配（否则 hp 常数特征会给出 1.0 假峰值）
            self.state = "blank"
            info.update(ok=False, why="blank", state=self.state)
            self.miss += 1
            return info
        # 刚判定过“没有小地图”后的短暂保持：菜单/遮挡画面里偶尔某一帧
        # 又出现一个橙色 UI 图标，不能让这一帧立刻恢复匹配。
        if not force_global and time.time() < self.occluded_until:
            self.state = "occluded"
            info.update(ok=False, why="occluded:hold", state=self.state)
            return info
        # 朝向优先读箭头：即使这一帧位置没解出来，镜头转动也要立刻反映到地图箭头上
        self.update_face_arrow(patch)
        if self.hud_gate:
            if self.hud_ok:
                self.hud_miss = 0
                self.hud_seen += 1
            else:
                self.hud_miss += 1
            # 只在这套画面上确实见过中心标记后才启用缺失门控：
            # 某些分辨率/滤镜下中心标记本来就不明显，没见过就门控会把正常小地图全部误停。
            if self.hud_seen >= 1 and self.hud_miss >= 1:
                # 找不到小地图中心标记：多半是地图/菜单盖住了小地图。
                # 不能等第二帧——第一帧就可能把菜单纹理匹配成“正常位置”，
                # 所以这一帧直接跳过，宁可少一帧也不上报假坐标。
                self.state = "occluded"
                info.update(ok=False, why="occluded", state=self.state)
                self.miss += 1
                self.occluded_until = time.time() + 0.50
                self.reacquire_after = time.time() + 0.30
                return info
        # 箭头读完之后再抹 HUD：红色路线/金色图标会把分数压下去。纹理必须先算再抹——抹完画面变平，会误判成"低纹理"降门槛
        self.texture = patch_texture(patch)
        info["texture"] = info["tex_before"] = round(self.texture, 1)
        patch = hudmask.clean(patch)
        info["tex_after"] = round(patch_texture(patch), 1)
        t1 = time.time()
        if self.x is not None and not force_global and time.time() - self.last_scale_check > thr("scale_recheck_seconds", 1.5):
            self.last_scale_check = time.time()
            self.recalib_scale(patch)
            t1 = time.time()
        if self.x is None or force_global:
            if not force_global and time.time() < self.reacquire_after:
                self.state = "search"
                info.update(ok=False, why="backoff", state=self.state)
                return info
            fix = self.reacquire(patch)
        else:
            speed = self.speed_per_frame()
            pad = int(min(220, max(80, 70 + 2.2 * speed + pad_extra)))
            # 种子偏了几十像素时，第一帧匹配到的新位置还在 pending；
            # 下一帧搜索范围必须覆盖 pending，否则会一直在旧种子附近打转。
            if self.pending:
                pad = int(min(240, max(pad, math.hypot(
                    self.pending[0] - self.x, self.pending[1] - self.y) + 30)))
            fix = self.locate_local(patch, pad)
        info["match_ms"] = (time.time() - t1) * 1000
        info["total_ms"] = (time.time() - t0) * 1000
        # 缩放比闸：认出来的位置必须和该图标定 scale 贴住（±20%），差得多说明锁到了别的
        # 地图区域或别的画面。这一帧按"没认出"处理，宁可回到未定位也不给稳定错位。
        # 判据按图取：云游戏地图 200 的标定 scale 本来就是 2.272，不能拿 1.135 比。
        if fix is not None and not geometry.scale_close(fix.get("s"), self.calib_scale(fix.get("key"))):
            bad = (fix.get("key"), round(float(fix.get("s") or 0.0), 3))
            if bad != self.last_scale_bad:            # 同一组异常值只打一次，别每帧刷屏
                self.last_scale_bad = bad
                print("minimap scale-miss", bad[0], bad[1],
                      "calib", round(self.calib_scale(fix.get("key")), 3), flush=True)
            fix = None
        elif fix is not None:
            self.last_scale_bad = None
        if fix is None:
            self.state = "search"
            info.update(ok=False, why="nofix", state=self.state)
            self.miss += 1
            if self.x is None:
                # 已在全区搜索状态又失败（画面可能被遮挡/切出游戏）：退避，别每帧都全图搜
                self.reacquire_after = time.time() + 0.50
                self.geo_fail += 1
                if self.geo_fail >= 3:
                    # 连续搜不到：可能改了分辨率/宽高比/窗口大小，换 HUD 缩放假设重试
                    self.geo_fail = 0
                    fix2 = self.try_geometries()
                    if fix2 is not None and geometry.scale_close(
                            fix2.get("s"), self.calib_scale(fix2.get("key"))):
                        fix = fix2
                        info.update(ok=True, **fix)
                        info["accepted"] = True
                        info["why"] = "geom"
                        info["state"] = "reacquire"
                        self.state = "reacquire"
                        self.set_fix(fix)
                        return info
                    info["why"] = "nofix-geom"
            elif self.miss >= int(thr("miss_before_reacquire", 4)):
                self.x = self.y = self.s = self.key = None  # 旧图不可信，丢 key 走 identify() 跨图识别；y/s 一起清，日志不再显示半截坐标
                self.reacquire_after = time.time() + 0.50
            return info
        info.update(ok=True, **fix)
        if self.x is not None and fix.get("key") == self.key:      # 距上次采信位置的地图 px（换图/未锁留空）
            info["d_prev"] = math.hypot(fix["x"] - self.x, fix["y"] - self.y)
        # --- 采信逻辑
        if self.x is None or force_global:
            self.first, confirmed = geometry.confirm_first(
                self.first, fix, int(thr("first_confirm_frames", 3)), 120.0,
                thr("min_score_first_weak", 0.50), thr("min_psr_first", 0.50))
            if ((fix["score"] >= thr("min_score_reacquire", 0.62)
                    and float(fix.get("psr", 0.0) or 0.0) >= thr("min_psr_reacquire", 0.03))
                    or confirmed):
                self.set_fix(fix)
                info["accepted"] = True
                info["why"] = "reacquire"
                self.state = "reacquire"
                info["state"] = self.state
            else:
                info["accepted"] = False
                info["why"] = "weak"
                self.state = "weak"
                info["state"] = self.state
                self.miss += 1
                # 弱匹配没有可信位置：退避 0.5s，避免下一帧继续全区慢搜
                self.reacquire_after = time.time() + 0.50
        elif fix["key"] != self.key:
            # 换图：需要连续两帧同一张图
            info["accepted"] = False
            info["why"] = "mapchange"
            self.state = "weak"
            info["state"] = self.state
            self.miss += 1
            if self.miss >= 2:
                self.set_fix(fix)
                self.miss = 0
                info["accepted"] = True
                info["why"] = "mapswitch"
                self.state = "track"
                info["state"] = self.state
        else:
            d = math.hypot(fix["x"] - self.x, fix["y"] - self.y)
            step_px = self.speed_per_frame()
            jump_max = max(thr("jump_max_px", 70.0), 6.0 * step_px)
            psr = float(fix.get("psr", 0.0) or 0.0)
            low_texture = self.texture < thr("low_texture_var", 1800.0)
            psr_min = thr("min_psr_low_texture", 0.03) if low_texture else thr("min_psr", 0.04)
            strong = fix["score"] >= self.min_score() and psr >= psr_min
            weak_ok = False
            if not strong and fix["score"] >= thr("min_score_weak", 0.32):
                pred = self.predict()
                if pred is not None:
                    pe = math.hypot(fix["x"] - pred[0], fix["y"] - pred[1])
                    # 低纹理（草原/水面）时峰值天然低，只要和运动外推吻合就采信。
                    # P2：弱匹配额外要求一个更低的 psr，避免重复纹理的假峰。
                    if (psr >= thr("min_psr_weak", 0.02)
                            and pe <= max(thr("predict_px", 10.0), 2.5 * step_px + 6.0)):
                        weak_ok = True
            # P2 时序门控：偏离运动外推超过 max(20, 2.5×每帧位移) 时按可疑跳变处理。
            # 和原来的 jump_max 共用 pending 队列，连续 confirm_frames 帧一致才放行。
            pred = self.predict()
            pred_far = False
            if pred is not None:
                pe = math.hypot(fix["x"] - pred[0], fix["y"] - pred[1])
                pred_far = pe > max(20.0, 2.5 * step_px)
            if (not strong and not weak_ok) or (strong and d > jump_max) or pred_far:
                if self.pending and math.hypot(fix["x"] - self.pending[0], fix["y"] - self.pending[1]) < 120:
                    self.pending_count += 1
                else:
                    self.pending = (fix["x"], fix["y"])
                    self.pending_count = 1
                info["accepted"] = False
                info["why"] = "gate"
                self.state = "weak"
                info["state"] = self.state
                self.miss += 1
                if self.pending_count >= int(thr("confirm_frames", 3)) and self.pending and strong:
                    # 连续确认且分数够（局部搜索解不出真正的传送，低分的一律不接受）
                    self.set_fix(dict(key=fix["key"], x=self.pending[0], y=self.pending[1],
                                      s=fix["s"], score=fix["score"], psr=psr))
                    self.pending = None
                    self.pending_count = 0
                    info["accepted"] = True
                    info["why"] = "teleport"
                    self.state = "track"
                    info["state"] = self.state
                    return info
                if self.miss >= int(thr("miss_before_reacquire", 4)):
                    self.x = self.y = self.s = self.key = None  # 弱峰撑不住，丢 key 强制跨图识别
                    self.reacquire_after = time.time() + 0.50
                return info
            self.pending = None
            self.pending_count = 0
            self.set_fix(fix)
            info["accepted"] = True
            info["why"] = "track" if strong else "track-weak"
            self.state = "track" if strong else "weak"
            info["state"] = self.state
        return info

    def min_score(self):
        # 实测峰值：白天 ~0.82，黄昏 ~0.72；误匹配次峰 ~0.28。
        # P2：低纹理（草原/水面）只放宽少量，仍由 psr + 运动一致性兜底。
        default = 0.58 if self.feat == "hp" else 0.40
        score = thr("min_score_%s" % self.feat, default)
        if self.texture < thr("low_texture_var", 1800.0):
            score -= thr("low_texture_score_drop", 0.06)
        return max(0.20, score)

    def calib_scale(self, key):
        """该图在小地图标定里的缩放比基准（nav3_calib.json 的 maps[key].scale）。

        没有标定就退回 1.135（原生客户端的基准值）。注意这是逐图取值的：
        地图 200 是 2.272，拿 1.135 去比会一律判否。
        """
        try:
            return CALIB["maps"].get(key or "", {}).get("scale", 1.135)
        except Exception:
            return 1.135

    def set_fix(self, fix):
        self.key = fix["key"]
        self.x = fix["x"]
        self.y = fix["y"]
        self.s = fix["s"]
        self.score = fix["score"]
        self.psr = float(fix.get("psr", 0.0) or 0.0)
        self.miss = self.geo_fail = 0
        self.first = None
        self.hist.append((fix["x"], fix["y"], time.time()))
        self.stat.append(fix["score"])
        self.track.append((time.time(), fix["x"], fix["y"]))
        self.update_face()
        self.last_ok_t = time.time()
        now = self.last_ok_t
        self.centerer.on_ok((self.cx, self.cy, self.r))   # 记下这次成功的圆心，掉锁回退时优先回到它
        if self.enable_lastpos and now - self._lastpos_at >= 1.0:
            self._lastpos_at = now
            self.save_lastpos()

    def save_lastpos(self):
        """原子写 lastpos.json（临时文件 + os.replace），每次采信后节流 1s。"""
        if self.x is None or not self.key:
            return
        data = {
            "map": self.key,
            "x": round(float(self.x), 2),
            "y": round(float(self.y), 2),
            "s": round(float(self.s or 0.0), 4),
            "t": time.time(),
            "match_ver": map_version(self.key),
        }
        tmp = LASTPOS_PATH + ".tmp"
        try:
            with open(tmp, "w", encoding="utf-8") as f:
                json.dump(data, f, separators=(",", ":"))
            os.replace(tmp, LASTPOS_PATH)
        except Exception:
            try:
                os.remove(tmp)
            except Exception:
                pass

    # -------------------------------------------------- 相机朝向（原地转视角）
    def arrow_face(self, patch):
        """从小地图中心的玩家箭头读相机朝向。

        箭头是一枚亮橙色三角（带白描边），中心固定在小地图正中。
        返回 (angle, conf)，angle 0=正北、顺时针；conf 0..1，低置信时返回 None。
        """
        if patch is None or getattr(patch, "ndim", 0) != 3:
            return None, 0.0
        side = patch.shape[0]
        half = int(CALIB.get("mini", {}).get("arrow_half", 11))
        i0 = int((side - 1) / 2.0) - half
        i1 = i0 + 2 * half + 1
        if i0 < 0 or i1 > side:
            return None, 0.0
        sub = patch[i0:i1, i0:i1]
        b = sub[:, :, 0].astype(np.int16)
        g = sub[:, :, 1].astype(np.int16)
        r = sub[:, :, 2].astype(np.int16)
        # 玩家箭头是饱和的暖色（R 高、G 中高、B 低），与地形/道路的黄褐色区分开。
        # 阈值放够宽，让白描边内侧的橙也能连成一块，取最大的那块轮廓。
        m = ((r > 190) & (g > 115) & (b < 190) & ((r - b) > 25)).astype(np.uint8)
        cnts, _ = cv2.findContours(m, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
        if not cnts:
            return None, 0.0
        blob = max(cnts, key=cv2.contourArea)
        area = float(cv2.contourArea(blob))
        if area < 34:
            return None, 0.0
        M = cv2.moments(blob)
        if M["m00"] <= 0:
            return None, 0.0
        mx, my = M["m10"] / M["m00"], M["m01"] / M["m00"]
        hull = cv2.convexHull(blob).reshape(-1, 2).astype(np.float32)
        d = np.hypot(hull[:, 0] - mx, hull[:, 1] - my)
        k = int(np.argmax(d))
        if float(d[k]) < 5.0:
            return None, 0.0
        # 图像坐标 → 角度：0=正北（上方），顺时针
        ang = math.degrees(math.atan2(float(hull[k, 0]) - mx, -(float(hull[k, 1]) - my))) % 360.0
        conf = min(1.0, area / 55.0) * min(1.0, float(d[k]) / 7.5)
        return ang, conf

    def update_face_arrow(self, patch):
        """每帧更新「箭头读到的朝向」。站桩转视角时位移为 0，只有它能反映镜头转动。"""
        ang, conf = self.arrow_face(patch)
        # 低置信橙色斑块不算“小地图中心标记”：角色菜单里的星形/橙色 UI
        # 也能被 arrow_face 找到，之前会把 hud_ok 置 true，导致门控失效。
        self.hud_ok = ang is not None and conf >= 0.30
        if ang is None or conf < 0.30:
            self.face_arrow_conf = 0.0
            self.face_arrow_miss += 1
            if self.face_arrow_miss >= 3:
                self.face_arrow = None
            return
        self.face_arrow_miss = 0
        if self.face_arrow is None or self.face_arrow_conf < 0.25:
            self.face_arrow = ang
            self.arrow_outlier = 0
        else:
            diff = ((ang - self.face_arrow + 540) % 360) - 180
            if abs(diff) > 90:
                # 突然反了 90° 以上：多半是把地图上的其他橙色图标当成了箭头。
                # 要连续两帧都这么指才认，避免箭头被打到反方向再弹回来（这就是"乱晃"）。
                self.arrow_outlier += 1
                if self.arrow_outlier < 2:
                    self.face_arrow_conf = conf
                    return
            else:
                self.arrow_outlier = 0
            # 转镜头通常很快：大角度差异直接跟（不留拖尾），只有小幅噪声才平滑
            self.face_arrow = ang if abs(diff) > 60 else (self.face_arrow + diff * 0.35) % 360.0
        self.face_arrow_conf = conf

    def face_for_post(self):
        """上报用朝向：一律用实际移动方向。

        小地图中心那枚橙色图标不是"指向箭头"（实测是任务气泡/装饰），
        按它算出来的角度和真实朝向差 40~50°，走着走着重心就会歪成"斜着走"。
        所以朝向只认位移：走动时 = 位移方向；站定时保持上一次，不乱转。
        """
        return self.facing

    def update_face(self):
        """朝向：小地图上没有玩家箭头（实测是任务气泡图标），所以用运动方向。

        位置量化到 1 地图像素，P2 把第一档窗口从 0.5s 收紧到 0.25s，
        让 90° 转向先由短窗口接住；短窗口位移不够时再逐级放宽到 1.2/2.5s。
        取第一个位移够大的窗口算角，再做轻度平滑；站定就保持上一次朝向。
        """
        if len(self.track) < 3:
            return
        now = time.time()
        t1, x1, y1 = self.track[-1]
        for span, min_d in ((0.25, 6.0), (1.2, 14.0), (2.5, 20.0)):
            old = None
            for (t, x, y) in self.track:
                if now - t >= span:
                    old = (t, x, y)
            if old is None or t1 - old[0] < span * 0.6:
                continue
            dx, dy = x1 - old[1], y1 - old[2]
            d = math.hypot(dx, dy)
            if d < min_d:
                continue
            ang = math.degrees(math.atan2(dx, -dy)) % 360.0
            self.face_speed = d / max(1e-3, t1 - old[0])
            diff = ((ang - self.facing + 540) % 360) - 180
            # 小角度继续轻度平滑；大角度（90° 转向）直接把目标交给前端，
            # 由 WPF 唯一一级 SmoothAngle 平滑，避免源端 0.35 混合再叠加一层滞后。
            self.facing = ang if abs(diff) > 30 else (self.facing + diff * 0.35) % 360.0
            self.facing_locked = True
            return
        # 还没定过朝向：退一步用最长窗口 + 低阈值，别一直指正北
        if not self.facing_locked and len(self.track) >= 10:
            t0, x0, y0 = self.track[0]
            dx, dy = x1 - x0, y1 - y0
            if math.hypot(dx, dy) >= 10.0 and t1 - t0 >= 1.0:
                self.facing = math.degrees(math.atan2(dx, -dy)) % 360.0
                self.facing_locked = True

    def predict(self):
        """按最近两次采信的位移外推当前位置（用于低纹理区域的连续性把关）。"""
        if len(self.hist) < 2:
            return None
        (x1, y1, t1), (x2, y2, t2) = self.hist[-2], self.hist[-1]
        dt = t2 - t1
        if dt <= 1e-3:
            return None
        k = (time.time() - t2) / dt
        k = max(0.0, min(3.0, k))
        return x2 + (x2 - x1) * k, y2 + (y2 - y1) * k

    def speed_per_frame(self):
        """最近一次位置变化的每帧位移（地图像素），用于自适应搜索范围。"""
        if len(self.hist) < 2:
            return 0.0
        (x1, y1, t1), (x2, y2, t2) = self.hist[-2], self.hist[-1]
        return math.hypot(x2 - x1, y2 - y1)

    def speed_per_sec(self):
        if len(self.hist) < 2:
            return 0.0
        (x1, y1, t1), (x2, y2, t2) = self.hist[-2], self.hist[-1]
        return math.hypot(x2 - x1, y2 - y1) / max(1e-3, t2 - t1)

    def post(self, facing=None):
        if not self.post_url or self.x is None:
            return False
        # 注意：悬浮窗的 Number() 解析不跳过冒号后的空格，必须用紧凑 JSON
        face = self.face_for_post() if facing is None else facing
        body = json.dumps({"map": self.key, "x": round(self.x, 1), "y": round(self.y, 1),
                           "facing": round(face, 1), "view": round(face, 1),
                           "state": self.state,
                           "conf": round(float(self.score), 3),
                           "psr": round(float(self.psr), 3),
                           "texture": round(float(self.texture), 1),
                           "age_ms": int(max(0.0, time.time() - self.last_ok_t) * 1000)},
                          separators=(",", ":")).encode()
        return self._push(body)

    def post_fail(self, why):   # 失败原因上报；限流在 wincap.failure_payload（原因变化即推，同种最长 1 秒一次）
        return self._push(wincap.failure_payload(why, self.state, bool(self.post_url),
                                                extra_fn=self.fail_extra))

    def fail_extra(self):
        """失败包的附加信息：抓的是哪个窗口 + 最近一帧抓图。

        界面用这两样就能分清「窗口选错了」和「窗口对了但没认出小地图」，
        所以窗口元信息每次都带，抓图只在真正推送时落盘一次（限流在 failure_payload）。
        """
        d = {}
        meta = wincap.window_meta(self.hwnd)
        if meta:
            d.update(meta)
        if self.last_patch is not None:
            try:
                cv2.imencode(".png", self.last_patch)[1].tofile(FAIL_FRAME_PATH)
                d["frame"] = FAIL_FRAME_NAME
                d["frame_t"] = int(time.time())
            except Exception:
                pass
        return d

    def _push(self, body):
        if not body: return False   # 空载荷（失败上报被限流时是 None）；keep-alive：25fps 每帧 POST 复用连接
        try:
            if self.http_conn is None:
                self.http_conn = http.client.HTTPConnection(self.post_host, self.post_port, timeout=0.4)
            self.http_conn.request("POST", self.post_path, body, {"Content-Type": "application/json"})
            self.http_conn.getresponse().read()
            return True
        except Exception:
            try: self.http_conn.close()
            except Exception: pass
            self.http_conn = None
            return False

    def seed_from_clickpoints(self):
        p = os.path.join(ROOT, "clickpoints.log")
        if not os.path.exists(p):
            return False
        try:
            lines = [l.strip() for l in open(p, encoding="utf-8", errors="ignore") if l.strip()]
            if not lines:
                return False
            parts = dict(kv.split("=") for kv in lines[-1].split()[1:])
            self.key = parts.get("map")
            self.x = float(parts["x"])
            self.y = float(parts["y"])
            self.s = CALIB["maps"].get(self.key, {}).get("scale", 1.135)
            self.seed_fresh = True
            return True
        except Exception:
            return False

    def seed_from_lastpos(self):
        p = LASTPOS_PATH
        if not os.path.exists(p):
            return False
        try:
            with open(p, encoding="utf-8") as f:
                d = json.load(f)
            # 超过 10 分钟的种子只当“大致位置”，仍允许局部优先；
            # 底图换过（match_ver 不一致）则直接丢弃，避免在旧图上跟错位置。
            if time.time() - float(d.get("t", 0.0)) > 600.0:
                return False
            key = str(d["map"])
            if key not in CALIB["maps"]:
                return False
            ver = d.get("match_ver") or ""
            if ver and ver != map_version(key):
                return False
            self.key = key
            self.x = float(d["x"])
            self.y = float(d["y"])
            self.s = float(d.get("s") or CALIB["maps"].get(key, {}).get("scale", 1.135))
            self.seed_fresh = True
            return True
        except Exception:
            return False


# ---------------------------------------------------------------- 命令
def fail_code(why):
    """内部 why → 界面认得的稳定前缀码（码表见 docs/定位日志口径.md）：旧写法
    split(":")[-1] 把 `occluded:hud` 截成 `hud`、把 `weak(sc=0.31)` 连数字发出去，
    界面等值匹配接不住就塌成默认文案。现在数字只进 nav3.csv 的列，码本身不带数字。
    """
    w = str(why or "")
    if w.startswith("grab:"):
        return w[5:] or "nofix"                      # 抓图类原因本身就是单码：window/client/small…
    if w.startswith("occluded:"):
        return {"covered": "covered", "hold": "occluded:hold"}.get(w[9:], "occluded")
    return w or "nofix"


def cmd_once(loc, post):
    info = loc.step(force_global=True)
    print(json.dumps(info, ensure_ascii=False, default=float))
    if post and info.get("ok") and info.get("accepted"):
        loc.post()
    return 0


def cmd_bench(loc):
    patch = loc.grab_patch()
    if patch is None:
        print("grab fail")
        return 1
    cv2.imencode(".png", patch)[1].tofile(os.path.join(HERE, "bench_patch.png"))
    if loc.x is None:
        loc.key = "100"
        loc.x, loc.y = 1783.5, 3488.5
    print("bench at", loc.key, loc.x, loc.y)
    for feat in FEATURES:
        ms = MapSet(feat)
        pyr = ms.pyramid_for(loc.key)
        pf = patch_feat(feat, patch)
        row = []
        for s in (1.06, 1.10, 1.14, 1.18, 1.22, 2.20, 2.27, 2.34):
            pyr = ms.pyramid_for(loc.key, s=s)
            r = match_region(pyr[1.0], pf, loc.mask, s, 1.0, 80, loc.x, loc.y)
            if r is None:
                row.append("%.2f:none" % s)
            else:
                row.append("%.2f:%.3f@%.0f,%.0f" % (s, r[0], r[1], r[2]))
        print("%-5s %s" % (feat, "  ".join(row)), flush=True)
    return 0


def rotate_log(path, limit=8 * 1024 * 1024):
    """日志只留最近 8MB + 一份上一轮，避免跑久了攒成几十 MB。"""
    try:
        if path and os.path.exists(path) and os.path.getsize(path) > limit:
            os.replace(path, path + ".1")
    except Exception:
        pass


def trim_working_set(min_ws_mb=300):
    """把自己进程的闲置页交还系统（Windows）。

    只在工作集确实偏大时才做。BLAS 线程已经压掉之后，常态工作集只有几十 MB，
    再每 60 秒 trim 一次只会把热页赶出去、下一帧再硬缺页读回来，白白增加卡顿。
    """
    try:
        if os.name != "nt":
            return
        import ctypes
        from ctypes import wintypes
        k32 = ctypes.windll.kernel32

        class PMC(ctypes.Structure):
            _fields_ = [("cb", wintypes.DWORD), ("PageFaultCount", wintypes.DWORD),
                        ("PeakWorkingSetSize", ctypes.c_size_t), ("WorkingSetSize", ctypes.c_size_t),
                        ("QuotaPeakPagedPoolUsage", ctypes.c_size_t), ("QuotaPagedPoolUsage", ctypes.c_size_t),
                        ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t), ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
                        ("PagefileUsage", ctypes.c_size_t), ("PeakPagefileUsage", ctypes.c_size_t)]

        pmc = PMC()
        pmc.cb = ctypes.sizeof(PMC)
        if ctypes.windll.psapi.GetProcessMemoryInfo(k32.GetCurrentProcess(), ctypes.byref(pmc), pmc.cb):
            if pmc.WorkingSetSize / (1024 * 1024) < min_ws_mb:
                return
        k32.SetProcessWorkingSetSize.argtypes = [ctypes.c_void_p, ctypes.c_size_t, ctypes.c_size_t]
        k32.SetProcessWorkingSetSize(k32.GetCurrentProcess(), ctypes.c_size_t(-1), ctypes.c_size_t(-1))
    except Exception:
        pass


def cmd_track(loc, post, fps, log_path, duration=None):
    rotate_log(log_path)
    log = open(log_path, "a", encoding="utf-8") if log_path else None
    if log:
        # 参数写进日志头：用户报「选了窗口还是定位不上」时，先看这行就能分清
        # 是没传 --proc / 少了 --manual，还是窗口对了但画面没匹配上。
        log.write("# start %s feat=%s post=%s proc=%s manual=%d\n"
                  % (time.strftime("%H:%M:%S"), loc.feat, post,
                     loc.proc or "(auto)", 1 if loc.proc_explicit else 0))
        log.flush()
    t_start = time.time()
    n = 0
    ok = 0
    miss = 0
    # 有可信 lastpos 时首帧先按局部搜索（pad 加宽到 160），失败下一帧再全区；
    # 没有种子仍走全区，避免用过期位置在错误区域“跟”起来。
    force = not loc.seed_fresh
    last_ok_t = 0.0
    last_post_face = None
    last_trim_t = time.time()
    paused_cover = False
    occluded_posted = False
    # 与 find_window 同一口径（640×480）：只认 900×600 会让 640~900 的窗口先被找到、
    # 再在这里被判不可用，卡在等待循环里什么都不报，界面只能干等。
    usable = lambda h: wincap.window_alive(h) and wincap.looks_like_game(
            h, wincap.MIN_GAME_W, wincap.MIN_GAME_H)
    try:
        while True:
            t0 = time.time()
            # 游戏窗口关掉之后旧句柄会失效，继续抓只会抓到桌面/其他窗口，
            # 读出一堆假坐标。这里定期校验，失效就回到"等游戏"状态，不再推送。
            if n % 30 == 0 and not usable(loc.hwnd):
                print("game window not usable (closed/minimized/too small), waiting...",
                      "hwnd=%s proc=%s alive=%s rect=%s" % (
                          loc.hwnd, loc.proc or "(auto)", wincap.window_alive(loc.hwnd),
                          wincap.window_rect(loc.hwnd) if loc.hwnd else None), flush=True)
                while not usable(loc.hwnd):
                    if wincap.window_alive(loc.hwnd):
                        loc.post_fail("small")   # 窗口在但太小：界面要能说「游戏窗口太小」
                    time.sleep(1.0)
                    h2 = wincap.find_window(loc.proc)
                    if h2:
                        loc.hwnd = h2
                print("game window found", flush=True)
                force = True
            # 每帧检查小地图区域是否仍被别的窗口挡住。只查圆心不够：
            # 一个窄浮窗/聊天窗只盖住小地图一角时，圆心仍是游戏，匹配却已经拿到混合画面。
            # 这里查圆心、四向、四角共 9 个点；任一被挡就整帧跳过，不抓图、不匹配。
            covered = False
            cr = wincap.client_rect(loc.hwnd) if wincap.window_alive(loc.hwnd) else None
            if cr is None:
                covered = True
            else:
                k = cr[2] / float(BASE_W)
                mx = cr[0] + int((loc.cx - 0.86 * loc.r) * k)
                my = cr[1] + int((loc.cy - 0.86 * loc.r) * k)
                mw = int(round(1.72 * loc.r * k))
                if not wincap.visible_rect(loc.hwnd, mx, my, mw, mw):
                    covered = True
            if covered:
                info = loc.occluded_info("covered")
                if not paused_cover:
                    print("minimap covered, pause locating...",
                          "hwnd=%s cr=%s center=%s" % (loc.hwnd, cr,
                                                       (round(loc.cx), round(loc.cy), round(loc.r))),
                          flush=True)
                    paused_cover = True
                    # 立刻把 occluded 状态发给客户端：否则客户端要等 4 秒超时才收起旧位置，
                    # 看起来就像遮挡期间还在“正常定位”。
                    if post and loc.x is not None:
                        loc.post()
                        occluded_posted = True
                force = True
            else:
                if paused_cover:
                    print("minimap visible again", flush=True)
                    paused_cover = False
                # 首帧：有 lastpos 时先局部；局部失败下一帧转全区。无种子则直接全区。
                pad_extra = 80.0 if (n == 0 and loc.seed_fresh) else 0.0
                info = loc.step(force_global=force, pad_extra=pad_extra)
                if n == 0 and loc.seed_fresh and not info.get("ok"):
                    # 局部搜索连画面都没拿到/完全没解出时才转全区；
                    # gate/teleport 是“种子偏了几十像素”，继续局部，pending 三帧后会采信。
                    force = str(info.get("why", "")).startswith(("grab", "nofix", "blank"))
                else:
                    force = False
            # 定期找回真正的游戏窗口：软件先启动、游戏后开，或者启动器窗口被误当成游戏时，
            # 只认一次窗口就会一直对着错的画面匹配，表现就是"永远定位不上"。
            if n % 100 == 0:
                h2 = wincap.find_window(loc.proc)
                if h2 and h2 != loc.hwnd:
                    loc.hwnd = h2
                    force = True
                    print("switch game window", flush=True)
            n += 1
            # 失败原因上报（限流在 post_fail 里）：让界面说清为什么没定位上；occluded 另有推送路径
            why = str(info.get("why", ""))
            if post and not info.get("ok") and (why.startswith("grab") or info.get("state") != "occluded"):
                loc.post_fail(fail_code(why))
            if info.get("state") == "occluded":
                if post and loc.x is not None and not occluded_posted:
                    # HUD 门控也可能判定遮挡（游戏内地图/菜单盖住小地图），同样通知客户端收起箭头。
                    loc.post()
                    occluded_posted = True
            # 注意：非 occluded 但也没有 accepted 的帧不要在这里把 occluded_posted 清掉，
            # 否则会每帧重发；只有真正采信新位置时才在下面复位。
            if info.get("ok") and info.get("accepted"):
                miss = 0
                ok += 1
                last_ok_t = time.time()
                occluded_posted = False
                if post:
                    loc.post()
                    last_post_face = loc.face_for_post()
            else:
                miss += 1
                # 连续两帧没有可采信结果：立刻发一条 occluded，让客户端收起旧箭头。
                # 以前只有 grab/covered 走 occluded，菜单画面被“弱匹配”吞掉时客户端
                # 会继续显示上一帧位置，看起来就像遮挡期间仍定位正常。
                if post and loc.x is not None and miss >= 2 and not occluded_posted:
                    loc.state = "occluded"
                    loc.post()
                    occluded_posted = True
                if miss >= 45:
                    # 连续 ~2 秒匹配不上：换窗口 + 强制重新全局定位
                    miss = 0
                    force = True
                    h2 = wincap.find_window(loc.proc)
                    if h2:
                        loc.hwnd = h2
            # 只有在"刚刚定位成功"的几百毫秒内才允许补发朝向。
            # 画面被别的窗口挡住/游戏不在前台时，抓到的根本不是小地图，
            # 这时算出来的朝向是垃圾值，补发只会让箭头乱转乱晃。
            if (not (info.get("ok") and info.get("accepted")) and post and loc.x is not None
                    and info.get("state") != "occluded"
                    and time.time() - last_ok_t < 0.8):
                f = loc.face_for_post()
                if last_post_face is None or abs(((f - last_post_face + 540) % 360) - 180) > 8:
                    loc.post()
                    last_post_face = f
            dt = time.time() - t0
            fps_now = 1.0 / max(1e-3, dt)
            loc.fps_ema = fps_now if loc.fps_ema == 0 else 0.9 * loc.fps_ema + 0.1 * fps_now
            if log:
                # 前 11 列语义不变（Diagnostics.cs 只 tail 文本、不解析列）；新 5 列见 docs/定位日志口径.md
                log.write("%.3f,%d,%s,%s,%s,%.3f,%.2f,%s,%.1f,%.1f,%.0f,%d,%.3f,%s,%.1f,%.1f\n" % (
                    info["t"] - t_start, n,
                    info.get("key", ""),
                    ("%.1f" % info["x"]) if info.get("x") is not None else "",
                    ("%.1f" % info["y"]) if info.get("y") is not None else "",
                    info.get("score", 0.0), info.get("s", 0.0) or 0.0,
                    info.get("why", ""),
                    info.get("grab_ms", 0.0), info.get("match_ms", 0.0),
                    loc.face_for_post(),
                    1 if info.get("accepted") else 0, float(info.get("psr", 0.0) or 0.0),
                    ("%.1f" % info["d_prev"]) if info.get("d_prev") is not None else "",
                    float(info.get("tex_before", 0.0) or 0.0), float(info.get("tex_after", 0.0) or 0.0)))
                if n % 10 == 0:
                    log.flush()
                # 跑久了日志会涨到几十 MB：每 300 帧检查一次，超 8MB 就滚存（先关再换，Windows 上打开的文件不能 rename）
                if n % 300 == 0:
                    try:
                        if os.path.getsize(log_path) > 8 * 1024 * 1024:
                            log.close()
                            rotate_log(log_path)
                            log = open(log_path, "a", encoding="utf-8")
                    except Exception:
                        pass
            # 每 60 秒把闲置页交还系统，避免任务管理器里的内存只涨不跌
            if time.time() - last_trim_t > 60.0:
                last_trim_t = time.time()
                trim_working_set()
            if n % 20 == 0:
                print("n=%d ok=%d/%d  feat=%s  %.1f fps  %s %s,%.0f sc=%.2f s=%.2f face=%.0f"
                      % (n, ok, n, loc.feat, loc.fps_ema, loc.key,
                         "-" if loc.x is None else "%.0f" % loc.x,
                         -1 if loc.y is None else loc.y,
                         loc.score, loc.s or 0, loc.facing), flush=True)
            if duration and time.time() - t_start > duration:
                break
            if fps > 0:
                slp = 1.0 / fps - dt
                if slp > 0:
                    time.sleep(slp)
    except KeyboardInterrupt:
        print("stopped")
    finally:
        if log:
            log.close()
        print("final n=%d ok=%d" % (n, ok))
    return 0


def cmd_patch(loc, path, seed=None):
    if seed:
        k, x, y = seed.split(",")
        loc.key, loc.x, loc.y = k, float(x), float(y)
        loc.s = CALIB["maps"].get(k, {}).get("scale", 1.135)
    patch = cv2.imdecode(np.fromfile(path, dtype=np.uint8), cv2.IMREAD_COLOR)
    if patch is None:
        print("patch read fail")
        return 1
    info = loc.step(patch=patch)
    print(json.dumps(info, ensure_ascii=False, default=float))
    return 0


def cmd_replay(loc, d, quiet=False):
    """回放一次录制目录，作为定位器的回归测试。"""
    import csv
    idx = os.path.join(d, "index.csv")
    rows = []
    with open(idx, encoding="utf-8") as f:
        for r in csv.reader(f):
            if len(r) >= 3 and r[0] != "t":
                rows.append((float(r[0]), int(r[1]), r[2]))
    if not rows:
        print("empty index")
        return 1
    nacc = 0
    scores = []
    psrs = []
    textures = []
    jumps = []
    prev = None
    t0 = time.time()
    tmatch = 0.0
    reasons = {}
    realtime = os.environ.get("NAV_REPLAY_REALTIME") == "1"
    for i, (t, n, fn) in enumerate(rows):
        if realtime:
            time.sleep(max(0.0, 1.0 / 25.0))
        patch = cv2.imdecode(np.fromfile(os.path.join(d, fn), dtype=np.uint8), cv2.IMREAD_COLOR)
        if patch is None:
            continue
        info = loc.step(patch=patch, force_global=(i == 0))
        tmatch += info.get("match_ms", 0.0)
        if not info.get("accepted"):
            why = str(info.get("why", "?"))
            reasons[why] = reasons.get(why, 0) + 1
        if info.get("ok"):
            scores.append(info["score"])
            psrs.append(info.get("psr", 0.0) or 0.0)
            textures.append(info.get("texture", 0.0) or 0.0)
            if info.get("accepted") and prev is not None and prev[0] == info["key"]:
                jumps.append(math.hypot(info["x"] - prev[1], info["y"] - prev[2]))
            if info.get("accepted"):
                nacc += 1
                prev = (info["key"], info["x"], info["y"])
        if not quiet and (i + 1) % 200 == 0:
            print("  %d/%d accepted=%d last=(%s %.0f,%.0f sc=%.2f)"
                  % (i + 1, len(rows), nacc, loc.key,
                     -1 if loc.x is None else loc.x, -1 if loc.y is None else loc.y, loc.score), flush=True)
    el = time.time() - t0
    print("frames=%d accepted=%d (%.1f%%)  %d fps  match %.1fms/frame"
          % (len(rows), nacc, 100.0 * nacc / max(1, len(rows)), len(rows) / max(1e-3, el),
             tmatch / max(1, len(rows))))
    if scores:
        sc = np.array(scores)
        print("score: mean %.3f  min %.3f  p10 %.3f  max %.3f"
              % (sc.mean(), sc.min(), np.percentile(sc, 10), sc.max()))
    if psrs:
        ps = np.array(psrs)
        print("psr: mean %.3f  p10 %.3f  p50 %.3f  p90 %.3f  max %.3f"
              % (ps.mean(), np.percentile(ps, 10), np.median(ps),
                 np.percentile(ps, 90), ps.max()))
    if textures:
        tx = np.array(textures)
        print("texture: p10 %.0f  p50 %.0f  p90 %.0f"
              % (np.percentile(tx, 10), np.median(tx), np.percentile(tx, 90)))
    if jumps:
        j = np.array(jumps)
        print("step: mean %.2f px  p99 %.1f  max %.1f  (地图像素/帧)" % (j.mean(), np.percentile(j, 99), j.max()))
    if reasons:
        top = sorted(reasons.items(), key=lambda kv: -kv[1])[:5]
        print("rejects: " + "  ".join("%s=%d" % (k, v) for k, v in top))
    print("final fix: %s %.1f,%.1f sc=%.3f s=%.2f"
          % (loc.key, loc.x if loc.x else -1, loc.y if loc.y else -1, loc.score, loc.s or 0))
    return 0


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--once", action="store_true")
    ap.add_argument("--bench", action="store_true")
    ap.add_argument("--patch", default=None, help="用单张 patch 图片做离线定位")
    ap.add_argument("--replay", default=None, help="回放录制目录（回归测试）")
    ap.add_argument("--quiet", action="store_true")
    ap.add_argument("--post", dest="post", action="store_true", default=True)
    ap.add_argument("--no-post", dest="post", action="store_false")
    ap.add_argument("--feat", default="hp", choices=list(FEATURES))
    ap.add_argument("--fps", type=float, default=0.0)
    ap.add_argument("--duration", type=float, default=0.0)
    ap.add_argument("--log", default=None)
    ap.add_argument("--record", default=None)
    ap.add_argument("--seed", default=None, help="map,x,y")
    ap.add_argument("--proc", default=None, help="游戏进程名前缀（如 azurpromilia / promilia）")
    ap.add_argument("--manual", action="store_true",
                    help="--proc 是用户在界面上手动选的窗口：复检只比进程名，不要求在白名单里")
    ap.add_argument("--post-url", default=None,
                    help="推送地址（默认 http://127.0.0.1:17777/position）；端口由 App 决定")
    ap.add_argument("--data-dir", default=None,
                    help="运行期写入目录（lastpos.json / lastfail.png / nav3.csv），默认脚本目录")
    args = ap.parse_args()

    apply_data_dir(args.data_dir)

    url = (args.post_url or "http://127.0.0.1:17777/position") if args.post else None
    lock_port = 17777
    if url:
        try:
            lock_port = urllib.parse.urlsplit(url).port or 17777
        except Exception:
            lock_port = 17777
    lock_name = lock_name_for_port(lock_port)
    if not single_instance(lock_name):
        print("已有定位器在运行，本实例退出（避免重复抓屏）. lock=%s" % lock_name, flush=True)
        return 0
    if args.log is None:
        args.log = os.path.join(DATA_DIR, "nav3.csv")
    loc = Locator(feat=args.feat, post_url=url, record=args.record, proc=args.proc,
                  proc_explicit=args.manual)
    if args.patch or args.replay:
        # 离线模式不需要游戏窗口，也不要写 lastpos（否则回放数据会污染真实热启动）；
        # 合成 patch/旧录像不一定有中心标记，关掉 HUD 门控，避免影响诊断结果。
        loc.enable_lastpos = False
        loc.hud_gate = False
        if args.seed:
            k, x, y = args.seed.split(",")
            loc.key, loc.x, loc.y = k, float(x), float(y)
            loc.s = CALIB["maps"].get(k, {}).get("scale", 1.135)
        if args.patch:
            return cmd_patch(loc, args.patch, args.seed)
        return cmd_replay(loc, args.replay, args.quiet)

    # 等游戏窗口/首次定位之前先把 4 张图的 512px 粗层建好，冷启动少 0.3s。
    loc.warm_coarse()
    if loc.hwnd is None:
        # 游戏可能尚未启动（例如 exe 先于游戏启动自动拉起定位器）。
        # 不要直接退出，而是循环等待游戏窗口出现，期间不推送。
        print("game window not found, waiting for game...", flush=True)
        # 门槛与 find_window 一致（640×480），否则 640~900 的窗口会被「找到→判不可用」卡死在这里
        while loc.hwnd is None or not wincap.looks_like_game(
                loc.hwnd, wincap.MIN_GAME_W, wincap.MIN_GAME_H):
            time.sleep(1.0)
            loc.hwnd = wincap.find_window(loc.proc)
        print("game window found", flush=True)
    if args.seed:
        parts = args.seed.split(",")
        loc.key, loc.x, loc.y = parts[0], float(parts[1]), float(parts[2])
        loc.s = CALIB["maps"].get(loc.key, {}).get("scale", 1.135)
    else:
        loc.seed_from_clickpoints() or loc.seed_from_lastpos()

    if args.bench:
        return cmd_bench(loc)
    if args.once:
        return cmd_once(loc, args.post)
    return cmd_track(loc, args.post, args.fps, args.log, args.duration or None)


if __name__ == "__main__":
    sys.exit(main())

