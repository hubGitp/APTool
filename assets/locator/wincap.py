# -*- coding: utf-8 -*-
"""窗口查找与屏幕抓图（Unity 全屏游戏只能按屏幕坐标 BitBlt，PrintWindow / GetDC(hwnd) 都是黑的）。

所有坐标都是物理像素（进程已声明 Per-Monitor DPI Aware v2）。
"""
import ctypes
import ctypes.wintypes as wt
import json
import time

import numpy as np

try:
    ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
except Exception:
    pass


class _BMI(ctypes.Structure):
    _fields_ = [("biSize", wt.DWORD), ("biWidth", wt.LONG), ("biHeight", wt.LONG),
                ("biPlanes", wt.WORD), ("biBitCount", wt.WORD), ("biCompression", wt.DWORD),
                ("biSizeImage", wt.DWORD), ("biXPelsPerMeter", wt.LONG), ("biYPelsPerMeter", wt.LONG),
                ("biClrUsed", wt.DWORD), ("biClrImportant", wt.DWORD)]


# 游戏进程名候选前缀（按优先级排列）。不同渠道/启动器下游戏本体 exe 名可能不同，
# 全部纳入匹配，避免因进程名不对导致"game window not found"。
PROC_PREFIXES = [
    "azurpromilia",
    "promilia",
    "manjuu",
    "azurlane",      # 部分渠道可能复用蛮啾其他命名
    "lvyu",
    "lüyao",
]

# 认窗口的最小尺寸（客户区之外的窗口矩形即可）。find_window 的进程名路径、
# 标题兜底、navpos3 的 usable() 与启动等待循环必须用同一口径，否则 640~900 的
# 窗口会被"找到 → 判不可用 → 再找到"来回踢，卡在等待里也不报原因。
MIN_GAME_W = 640
MIN_GAME_H = 480

# 窗口标题关键词（游戏窗口标题通常含这些字样，作为进程名匹配失败时的兜底）
WINDOW_TITLE_KEYS = [
    "蓝色星原",
    "旅谣",
    "azur promilia",
    "promilia",
    "辰蓝双星",
]

# 标题兜底匹配时必须排除的进程：星原地图助手自身的窗口标题也含「蓝色星原」，
# 不排除的话没开游戏时定位器会抓自己的地图窗口，读出一堆假坐标。
OWN_PROC_SKIP = {
    "星原地图助手.exe",
    "python.exe",
    "pythonw.exe",
}

# 标题兜底必须排除的系统壳进程：资源管理器打开 azurpromilia_game 文件夹后，
# 标题里带游戏关键词，会被误当成游戏窗口抓取（实测曾一直抓到被任务管理器盖住的资源管理器）。
TITLE_FALLBACK_SKIP = {
    "explorer.exe",
    "taskmgr.exe",
    "cmd.exe",
    "powershell.exe",
    "pwsh.exe",
    "windowsterminal.exe",
    "conhost.exe",
    "textinputhost.exe",
}


def is_game_process(name):
    """进程名是否属于游戏本体（选窗与定期复检共用）。"""
    name = (name or "").lower()
    return bool(name) and any(name.startswith(p) for p in PROC_PREFIXES)


def game_window_ok(hwnd, explicit=None):
    """句柄是否仍是要跟的窗口：游戏重开/抓到资源管理器时及时丢弃重找。

    explicit 非空 = 用户在界面上手动指定过进程（--proc + --manual）。此时只比进程名，
    不再要求落在 PROC_PREFIXES 白名单里：云游戏在 chrome.exe 里、客户端改名或加壳时，
    白名单必然判否，会把用户刚选好的窗口 3 秒一踢。

    没手动指定时也不能只认白名单：云游戏/改名客户端是 find_window 靠标题兜底选中的，
    复检若只认白名单，就会把刚找到的窗口每 3 秒踢一次——表现是小地图反复
    「被遮挡 → 暂停 → 恢复」，地图上的位置不停闪跳。所以这里和 find_window 同口径：
    标题命中游戏关键词的窗口也算数。
    """
    if not window_alive(hwnd):
        return False
    name = _proc_name_of(hwnd)
    if explicit:
        key = explicit.lower()
        if name and (name == key or name.startswith(key)):
            return True
        # 指定的是 A、用户现在看的是 B：设置里还留着 azurpromilia，云游戏却跑在 chrome 里。
        # find_window 靠标题兜底选出来的就是他现在看的那个窗口，这里必须认——否则每 3 秒
        # 踢一次，小地图反复「被遮挡 → 恢复」，地图上的位置不停闪跳（真机实测如此）。
    elif is_game_process(name):
        return True
    if not name or name in TITLE_FALLBACK_SKIP:
        return False
    title = _title_of(hwnd) or ""
    return any(k in title for k in WINDOW_TITLE_KEYS)


def window_meta(hwnd):
    """当前窗口的身份与客户区尺寸，用于失败上报（界面据此说清“抓的是哪个窗口”）。"""
    try:
        if not window_alive(hwnd):
            return None
        cl, ct, ww, wh = client_rect(hwnd)
        return {"winproc": _proc_name_of(hwnd), "wintitle": _title_of(hwnd).strip(),
                "winw": int(ww), "winh": int(wh)}
    except Exception:
        return None



def _proc_name_of(h):
    """获取窗口所属进程的可执行文件名（小写），失败返回空串。"""
    u = ctypes.windll.user32
    k32 = ctypes.windll.kernel32
    pid = wt.DWORD()
    u.GetWindowThreadProcessId(h, ctypes.byref(pid))
    hp = k32.OpenProcess(0x1000, False, pid.value)
    if not hp:
        return ""
    try:
        buf = ctypes.create_unicode_buffer(1024)
        size = wt.DWORD(1024)
        if k32.QueryFullProcessImageNameW(hp, 0, buf, ctypes.byref(size)):
            return buf.value.split("\\")[-1].lower()
        return ""
    finally:
        k32.CloseHandle(hp)


def _title_of(h):
    """获取窗口标题（小写）。"""
    u = ctypes.windll.user32
    buf = ctypes.create_unicode_buffer(512)
    u.GetWindowTextW(h, buf, 512)
    return buf.value.lower()


def find_window(proc_prefix=None):
    """查找游戏窗口。

    匹配策略（依次尝试）：
      1. 若传入 proc_prefix，按该前缀匹配进程名；
      2. 否则按 PROC_PREFIXES 多前缀匹配进程名；
      3. 仍找不到时，按窗口标题关键词兜底匹配。
    返回第一个匹配到的可见窗口句柄，找不到返回 None。
    """
    u = ctypes.windll.user32
    prefixes = [proc_prefix.lower()] if proc_prefix else PROC_PREFIXES
    found = []
    fallback = []

    @ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
    def enum(h, l):
        if not u.IsWindowVisible(h) or u.IsIconic(h):
            return True
        name = _proc_name_of(h)
        if not name or name in OWN_PROC_SKIP:
            return True
        for p in prefixes:
            if name.startswith(p):
                # 进程名命中优先，不再被 900x600 卡掉窗口化的小游戏
                _, _, w, hh = window_rect(h)
                if w >= MIN_GAME_W and hh >= MIN_GAME_H:
                    found.append(h)
                    return False
        # 标题兜底：排除资源管理器/任务管理器/终端等系统壳进程；
        # 门槛与进程名路径同口径，再小就交给 navpos3 报「游戏窗口太小」
        if name not in TITLE_FALLBACK_SKIP and looks_like_game(h, MIN_GAME_W, MIN_GAME_H):
            title = _title_of(h)
            for k in WINDOW_TITLE_KEYS:
                if k in title:
                    fallback.append(h)
                    break
        return True

    u.EnumWindows(enum, 0)
    if found:
        return found[0]
    return fallback[0] if fallback else None


def window_rect(hwnd):
    """返回窗口在屏幕上的 (left, top, width, height)，物理像素。"""
    u = ctypes.windll.user32
    r = wt.RECT()
    u.GetWindowRect(hwnd, ctypes.byref(r))
    return r.left, r.top, r.right - r.left, r.bottom - r.top


def client_rect(hwnd):
    """返回窗口**客户区**在屏幕上的 (left, top, width, height)，物理像素。

    窗口模式（有标题栏/边框）下，GetWindowRect 比客户区大一圈；
    小地图是按客户区左上角定位的，所以抓图必须用这个。
    """
    u = ctypes.windll.user32
    r = wt.RECT()
    if not u.GetClientRect(hwnd, ctypes.byref(r)):
        return None
    pt = wt.POINT(0, 0)
    if not u.ClientToScreen(hwnd, ctypes.byref(pt)):
        return None
    return pt.x, pt.y, r.right - r.left, r.bottom - r.top


def screen_size():
    u = ctypes.windll.user32
    return u.GetSystemMetrics(0), u.GetSystemMetrics(1)


# 失败原因上报的限流状态：原因变化即放行，同种原因最长 1 秒一次。
# 25fps 每帧都推会白烧 CPU 和界面刷新（界面只是用它换一句状态文案）。
_fail_last = {"why": None, "t": 0.0}


def failure_payload(why, state, enabled=True, extra_fn=None):
    """失败上报的载荷（bytes）；被限流或未启用推送时返回 None。

    why 取 grab_patch / step 的短代码：window / client / offscreen / covered / bitblt / small / nofix…
    extra_fn 只在真正要推送时调用（写失败帧 PNG 不便宜，不能每帧都写）。
    """
    now = time.time()
    if not enabled or (why == _fail_last["why"] and now - _fail_last["t"] < 1.0):
        return None
    _fail_last["why"], _fail_last["t"] = why, now
    payload = {"ok": False, "why": why, "state": state}
    if extra_fn:
        try:
            payload.update(extra_fn() or {})
        except Exception:
            pass
    return json.dumps(payload, separators=(",", ":")).encode()


def is_foreground(hwnd):
    return ctypes.windll.user32.GetForegroundWindow() == hwnd


def window_alive(hwnd):
    """窗口句柄是否仍然有效（游戏关闭后旧句柄必须丢弃，否则会继续抓桌面区域出假坐标）。"""
    try:
        return bool(hwnd) and bool(ctypes.windll.user32.IsWindow(hwnd))
    except Exception:
        return False


def visible_at(hwnd, x, y):
    """屏幕坐标 (x,y) 处最上层的是不是这个窗口（或其子窗口）。

    只读截屏是按屏幕坐标抓的：游戏窗口被资源管理器/聊天窗挡住时，
    抓到的是别的窗口内容，匹配出来的坐标和朝向全是垃圾，箭头就会乱晃。
    """
    try:
        u = ctypes.windll.user32
        h = u.WindowFromPoint(wt.POINT(int(x), int(y)))
        if not h:
            return False
        root = u.GetAncestor(h, 2)   # GA_ROOT
        return root == hwnd
    except Exception:
        return False


def covering_window(hwnd, x, y, w, h):
    """返回盖在目标矩形上的其它顶层窗口句柄；没有则 None。

    WindowFromPoint 只看采样点，窄浮窗/点击穿透的 WPF 浮窗可能漏掉；
    这里按 z-order 从目标窗口往上枚举，任何与矩形相交的可见顶层窗口都算遮挡。
    游戏自己的子窗口 / 本程序窗口跳过（悬浮窗本身不应该让定位停摆）。
    """
    try:
        u = ctypes.windll.user32
        hwnd = int(hwnd)
        x, y, w, h = int(x), int(y), int(w), int(h)
        cur = u.GetWindow(hwnd, 3)       # GW_HWNDPREV：z-order 中位于 hwnd 之上
        for _ in range(128):
            if not cur:
                break
            if (cur != hwnd and u.IsWindowVisible(cur)
                    and not u.IsIconic(cur)):
                root = u.GetAncestor(cur, 2)
                if root and root != hwnd:
                    l, t, ww, hh = window_rect(root)
                    # 0/1px 的桌面辅助窗口（资源管理器会在 0,0 挂一个 1×1 透明窗口）
                    # 不应该算遮挡；否则 visible_rect 会永久返回 False，定位一直停在
                    # “occluded”，箭头再也回不来。只有真正压住至少 4×4 像素的窗口才算。
                    if ww >= 4 and hh >= 4:
                        ix = min(x + w, l + ww) - max(x, l)
                        iy = min(y + h, t + hh) - max(y, t)
                        if ix >= 4 and iy >= 4:
                            name = _proc_name_of(root)
                            if name and name not in OWN_PROC_SKIP:
                                return root
            cur = u.GetWindow(cur, 3)
    except Exception:
        pass
    return None


def visible_rect(hwnd, x, y, w, h):
    """目标矩形是否完整属于游戏窗口：四角+中心无遮挡，且没有更高 z-order 的窗口压住。"""
    try:
        x, y, w, h = int(x), int(y), int(w), int(h)
        for px, py in ((x, y), (x + w - 1, y), (x, y + h - 1),
                       (x + w - 1, y + h - 1), (x + w // 2, y + h // 2)):
            if not visible_at(hwnd, px, py):
                return False
        return covering_window(hwnd, x, y, w, h) is None
    except Exception:
        return False


def looks_like_game(hwnd, min_w=MIN_GAME_W, min_h=MIN_GAME_H):
    """是否像一个游戏主窗口：可见、没最小化、尺寸够大。

    启动器/悬浮窗/提示框的标题里也可能带「蓝色星原」，不筛一下会抓错窗口，
    之后一直对着启动器画面匹配，永远定位不上。

    门槛默认取模块常量 MIN_GAME_W/H，与 find_window 保持一致；只在需要更严时传参。
    """
    try:
        u = ctypes.windll.user32
        if not u.IsWindowVisible(hwnd) or u.IsIconic(hwnd):
            return False
        l, t, w, h = window_rect(hwnd)
        return w >= min_w and h >= min_h
    except Exception:
        return False


def grab_rect(sx, sy, w, h):
    """从屏幕抓 sx,sy,w,h（物理像素）。每次重建 GDI 资源，慢但省心。"""
    return _GRABBER.grab(sx, sy, w, h)


class ScreenGrabber:
    """复用内存 DC / 位图缓冲的抓图器：同样区域反复抓约快 2~4 倍。"""

    def __init__(self):
        self.hdc_screen = None
        self.mem = None
        self.bmp = None
        self.size = None
        self.buf = None

    def _ensure(self, w, h):
        u, g = ctypes.windll.user32, ctypes.windll.gdi32
        if self.hdc_screen is None:
            self.hdc_screen = u.GetDC(0)
            if not self.hdc_screen:
                return False
        if self.size != (w, h):
            self.release(dc_only=False)
            self.hdc_screen = u.GetDC(0)
            self.mem = g.CreateCompatibleDC(self.hdc_screen)
            self.bmp = g.CreateCompatibleBitmap(self.hdc_screen, w, h)
            if not self.bmp:
                return False
            g.SelectObject(self.mem, self.bmp)
            self.buf = ctypes.create_string_buffer(w * h * 4)
            self.size = (w, h)
            self.bmi = _BMI()
            self.bmi.biSize = ctypes.sizeof(_BMI)
            self.bmi.biWidth = w
            self.bmi.biHeight = -h
            self.bmi.biPlanes = 1
            self.bmi.biBitCount = 32
        return True

    def grab(self, sx, sy, w, h):
        g = ctypes.windll.gdi32
        if w <= 0 or h <= 0:
            return None
        if not self._ensure(w, h):
            return None
        ok = g.BitBlt(self.mem, 0, 0, w, h, self.hdc_screen, sx, sy, 0x00CC0020)
        if not ok:
            self.release()
            return None
        g.GetDIBits(self.mem, self.bmp, 0, h, self.buf, ctypes.byref(self.bmi), 0)
        return np.frombuffer(self.buf, np.uint8, count=w * h * 4).reshape(h, w, 4)[:, :, :3].copy()

    def release(self, dc_only=True):
        u, g = ctypes.windll.user32, ctypes.windll.gdi32
        if self.bmp:
            g.DeleteObject(self.bmp)
            self.bmp = None
        if self.mem:
            g.DeleteDC(self.mem)
            self.mem = None
        if self.hdc_screen:
            u.ReleaseDC(0, self.hdc_screen)
            self.hdc_screen = None
        self.size = None
        self.buf = None


_GRABBER = ScreenGrabber()


def release():
    _GRABBER.release()



def grab_window(hwnd):
    l, t, w, h = window_rect(hwnd)
    if w <= 0 or h <= 0:
        return None
    return grab_rect(l, t, w, h)


def grab_window_part(hwnd, x, y, w, h):
    """抓窗口内 (x,y,w,h) 区域（窗口内相对像素）。"""
    l, t, _, _ = window_rect(hwnd)
    return grab_rect(l + int(round(x)), t + int(round(y)), int(w), int(h))
