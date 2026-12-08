import ctypes, ctypes.wintypes as wt, os, sys, time, json, math
import numpy as np, cv2

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.abspath(os.path.join(HERE, ".."))
MAPS = os.path.join(ROOT, "maps")
PID = 1612
VK = {}
def _vk(name):
    if not name:
        return None
    n = str(name).strip()
    up = n.upper()
    if len(up) == 1 and "A" <= up <= "Z":
        return ord(up)
    if len(up) == 1 and "0" <= up <= "9":
        return ord(up)
    if up.startswith("D") and up[1:].isdigit():
        return 0x30 + int(up[1:])
    if up.startswith("NUMPAD") and up[6:].isdigit():
        return 0x60 + int(up[6:])
    table = {"UP": 0x26, "DOWN": 0x28, "LEFT": 0x25, "RIGHT": 0x27, "SPACE": 0x20,
             "SHIFT": 0x10, "CONTROL": 0x11, "TAB": 0x09, "ENTER": 0x0D, "ESCAPE": 0x1B,
             "OEMCOMMA": 0xBC, "OEMPERIOD": 0xBE, "OEMQUESTION": 0xBF}
    if up in table:
        return table[up]
    if up.startswith("F") and up[1:].isdigit():
        i = int(up[1:])
        if 1 <= i <= 12:
            return 0x70 + i - 1
    return None

def load_keys():
    cfg = os.path.join(HERE, "keys.json")
    names = {"forward": "W", "back": "S", "left": "A", "right": "D"}
    if os.path.exists(cfg):
        try:
            names.update({k: v for k, v in json.load(open(cfg, encoding="utf-8")).items() if v})
        except Exception as ex:
            print("keys.json read failed", ex)
    keys = {}
    for k, v in names.items():
        code = _vk(v)
        if code is None:
            print("unknown key", k, v, "- fallback")
            code = {"forward": 0x57, "back": 0x53, "left": 0x41, "right": 0x44}[k]
        keys[k] = code
    print("keys:", names, "->", keys)
    return keys

KEYS = {}
STOP_DISTANCE = 4.0

u, g = ctypes.windll.user32, ctypes.windll.gdi32
ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
SIFT = cv2.SIFT_create(12000, 3, 0.02)
BF = cv2.BFMatcher(cv2.NORM_L2)
MAP_IDS = {"200": "200000", "100": "100000", "101": "101000", "701": "701000"}
FEATS = {}


def load_feats():
    for k in ("200", "100", "101"):
        p = os.path.join(MAPS, "%s_sift.npz" % k)
        if os.path.exists(p):
            z = np.load(p)
            FEATS[k] = (z["kp"], z["des"], float(z["size"]))
    print("maps loaded", list(FEATS))


def find_window():
    u = ctypes.windll.user32
    k32 = ctypes.windll.kernel32
    found = []

    @ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
    def enum(h, l):
        pid = wt.DWORD()
        u.GetWindowThreadProcessId(h, ctypes.byref(pid))
        if not u.IsWindowVisible(h):
            return True
        hp = k32.OpenProcess(0x1000, False, pid.value)
        if not hp:
            return True
        buf = ctypes.create_unicode_buffer(1024)
        size = wt.DWORD(1024)
        ok = k32.QueryFullProcessImageNameW(hp, 0, buf, ctypes.byref(size))
        k32.CloseHandle(hp)
        if ok:
            name = buf.value.split("\\")[-1].lower()
            if name.startswith("azurpromilia"):
                found.append(h)
        return True

    u.EnumWindows(enum, 0)
    best = None
    bestArea = 0
    for h in found:
        rc = wt.RECT()
        u.GetClientRect(h, ctypes.byref(rc))
        area = rc.right * rc.bottom
        if area > bestArea:
            bestArea = area
            best = h
    return best


class BMI(ctypes.Structure):
    _fields_ = [("biSize", wt.DWORD), ("biWidth", wt.LONG), ("biHeight", wt.LONG),
                ("biPlanes", wt.WORD), ("biBitCount", wt.WORD), ("biCompression", wt.DWORD),
                ("biSizeImage", wt.DWORD), ("biXPelsPerMeter", wt.LONG), ("biYPelsPerMeter", wt.LONG),
                ("biClrUsed", wt.DWORD), ("biClrImportant", wt.DWORD)]


def capture(hwnd):
    rect = wt.RECT()
    u.GetClientRect(hwnd, ctypes.byref(rect))
    cw, ch = rect.right, rect.bottom
    hdc = u.GetWindowDC(hwnd)
    mem = g.CreateCompatibleDC(hdc)
    bmp = g.CreateCompatibleBitmap(hdc, cw, ch)
    g.SelectObject(mem, bmp)
    u.PrintWindow(hwnd, mem, 2)
    bmi = BMI()
    bmi.biSize = ctypes.sizeof(BMI)
    bmi.biWidth = cw
    bmi.biHeight = -ch
    bmi.biPlanes = 1
    bmi.biBitCount = 32
    buf = ctypes.create_string_buffer(cw * ch * 4)
    g.GetDIBits(mem, bmp, 0, ch, buf, ctypes.byref(bmi), 0)
    img = np.frombuffer(buf, np.uint8).reshape(ch, cw, 4)[:, :, :3].copy()
    g.DeleteObject(bmp)
    g.DeleteDC(mem)
    u.ReleaseDC(hwnd, hdc)
    return img


def locate(img, key):
    kp, des, size = FEATS[key]
    h, w = img.shape[:2]
    best = None
    for rx in (0.070, 0.076, 0.082, 0.088):
        for ry in (0.104, 0.112, 0.120, 0.128):
            r = 0.05 * w
            box = int(round(r * 160 / 67))
            x0, y0 = int(rx * w - box / 2), int(ry * h - box / 2)
            if x0 < 0 or y0 < 0 or x0 + box > w or y0 + box > h:
                continue
            crop = img[y0:y0 + box, x0:x0 + box]
            gray = cv2.resize(cv2.cvtColor(crop, cv2.COLOR_BGR2GRAY), (160, 160), interpolation=cv2.INTER_AREA)
            mask = np.zeros((160, 160), np.uint8)
            cv2.circle(mask, (79, 79), 67, 255, -1)
            cv2.circle(mask, (79, 79), 14, 0, -1)
            kps, qd = SIFT.detectAndCompute(gray, mask)
            if qd is None or len(kps) < 8:
                continue
            knn = BF.knnMatch(qd, des, k=2)
            good = [m for m, nb in knn if m.distance < 0.75 * nb.distance]
            if len(good) < 10:
                continue
            src = np.float32([kps[m.queryIdx].pt for m in good]).reshape(-1, 1, 2)
            dst = np.float32([kp[m.trainIdx] for m in good]).reshape(-1, 1, 2)
            M, inl = cv2.estimateAffinePartial2D(src, dst, method=cv2.RANSAC, ransacReprojThreshold=3.0)
            if M is None or inl.sum() < 16:
                continue
            a, b = M[0, 0], M[1, 0]
            x = a * 79 - b * 79 + M[0, 2]
            y = b * 79 + a * 79 + M[1, 2]
            if not (0 <= x < size and 0 <= y < size):
                continue
            score = int(inl.sum())
            if best is None or score > best[0]:
                best = (score, x, y, rx, ry)
    return best


def match_at(img, cx, cy, r, key):
    kp, des, size = FEATS[key]
    h, w = img.shape[:2]
    box = int(round(r * 160 / 67))
    x0, y0 = int(cx - box / 2), int(cy - box / 2)
    if x0 < 0 or y0 < 0 or x0 + box > w or y0 + box > h:
        return None
    crop = img[y0:y0 + box, x0:x0 + box]
    gray = cv2.resize(cv2.cvtColor(crop, cv2.COLOR_BGR2GRAY), (160, 160), interpolation=cv2.INTER_AREA)
    mask = np.zeros((160, 160), np.uint8)
    cv2.circle(mask, (79, 79), 67, 255, -1)
    cv2.circle(mask, (79, 79), 14, 0, -1)
    kps, qd = SIFT.detectAndCompute(gray, mask)
    if qd is None or len(kps) < 8:
        return None
    knn = BF.knnMatch(qd, des, k=2)
    good = [m for m, nb in knn if m.distance < 0.75 * nb.distance]
    if len(good) < 10:
        return None
    src = np.float32([kps[m.queryIdx].pt for m in good]).reshape(-1, 1, 2)
    dst = np.float32([kp[m.trainIdx] for m in good]).reshape(-1, 1, 2)
    M, inl = cv2.estimateAffinePartial2D(src, dst, method=cv2.RANSAC, ransacReprojThreshold=3.0)
    if M is None or inl.sum() < 16:
        return None
    a, b = M[0, 0], M[1, 0]
    xx = a * 79 - b * 79 + M[0, 2]
    yy = b * 79 + a * 79 + M[1, 2]
    if not (0 <= xx < size and 0 <= yy < size):
        return None
    return (int(inl.sum()), float(xx), float(yy), cx, cy, r)


def calibrate(img, key):
    h, w = img.shape[:2]
    cx0 = 0.0755 * w
    cy0 = 0.1134 * h
    r0 = 0.05 * w
    res = match_at(img, cx0, cy0, r0, key)
    if res is not None and res[0] >= 25:
        return (res[0], res[1], res[2], cx0, cy0, r0, key)
    roi = img[0:int(h * 0.30), 0:int(w * 0.30)]
    gray = cv2.medianBlur(cv2.cvtColor(roi, cv2.COLOR_BGR2GRAY), 7)
    circles = cv2.HoughCircles(gray, cv2.HOUGH_GRADIENT, dp=1.5, minDist=w * 0.08,
                               param1=120, param2=45,
                               minRadius=int(w * 0.03), maxRadius=int(w * 0.08))
    if circles is None:
        return None
    best = None
    for c in circles[0]:
        cx, cy = float(c[0]), float(c[1])
        r = float(w) * 0.05
        rr = match_at(img, cx, cy, r, key)
        if rr and (best is None or rr[0] > best[0]):
            best = (rr[0], rr[1], rr[2], cx, cy, r, key)
    return best


def facing_from_arrow(img, rx, ry):
    h, w = img.shape[:2]
    cx, cy = int(rx * w), int(ry * h)
    r = max(8, int(0.014 * w))
    x0, y0 = max(0, cx - r), max(0, cy - r)
    crop = img[y0:cy + r, x0:cx + r]
    if crop.size == 0:
        return None
    b, gg, rr = crop[:, :, 0].astype(int), crop[:, :, 1].astype(int), crop[:, :, 2].astype(int)
    mask = (rr > 200) & (gg > 140) & (b < 130)
    ys, xs = np.nonzero(mask)
    if len(xs) < 6:
        return None
    mx, my = xs.mean(), ys.mean()
    d2 = (xs - mx) ** 2 + (ys - my) ** 2
    i = int(np.argmax(d2))
    return (math.degrees(math.atan2(xs[i] - mx, -(ys[i] - my))) + 360) % 360


def plog(msg):
    try:
        with open(os.path.join(ROOT, "pilot_debug.txt"), "a", encoding="utf-8") as f:
            f.write("%s %s\n" % (time.strftime("%H:%M:%S"), msg))
    except Exception:
        pass


class MOUSEINPUT(ctypes.Structure):
    _fields_ = [("dx", wt.LONG), ("dy", wt.LONG), ("mouseData", wt.DWORD),
                ("dwFlags", wt.DWORD), ("time", wt.DWORD), ("dwExtraInfo", ctypes.c_ulonglong)]


class MOUSE_INPUT(ctypes.Structure):
    class _U(ctypes.Union):
        _fields_ = [("mi", MOUSEINPUT)]
    _anonymous_ = ("u",)
    _fields_ = [("type", wt.DWORD), ("u", _U)]


def move_mouse(dx):
    inp = MOUSE_INPUT()
    inp.type = 0
    inp.mi.dx = int(dx)
    inp.mi.dy = 0
    inp.mi.mouseData = 0
    inp.mi.dwFlags = 0x0001
    inp.mi.time = 0
    inp.mi.dwExtraInfo = 0
    ctypes.windll.user32.SendInput(1, ctypes.byref(inp), ctypes.sizeof(MOUSE_INPUT))


PUL = ctypes.wintypes.ULONG
ULONG_PTR = ctypes.c_ulonglong if ctypes.sizeof(ctypes.c_void_p) == 8 else ctypes.c_ulong


class KEYBDINPUT(ctypes.Structure):
    _fields_ = [("wVk", wt.WORD), ("wScan", wt.WORD), ("dwFlags", wt.DWORD),
                ("time", wt.DWORD), ("dwExtraInfo", ULONG_PTR)]


class INPUT(ctypes.Structure):
    class _U(ctypes.Union):
        _fields_ = [("ki", KEYBDINPUT)]
    _anonymous_ = ("u",)
    _fields_ = [("type", wt.DWORD), ("u", _U)]


_u32 = ctypes.windll.user32
_u32.SendInput.argtypes = None
_u32.SendInput.restype = wt.UINT


def _send(vk, up):
    scan = _u32.MapVirtualKeyW(vk, 0)
    inp = INPUT()
    inp.type = 1
    inp.ki.wVk = 0
    inp.ki.wScan = scan
    inp.ki.dwFlags = 0x0008 | (0x0002 if up else 0)
    inp.ki.time = 0
    inp.ki.dwExtraInfo = 0
    _u32.SendInput(1, ctypes.byref(inp), ctypes.sizeof(INPUT))


K32 = ctypes.windll.kernel32


def force_foreground(hwnd):
    try:
        if u.GetForegroundWindow() == hwnd:
            return True
        u.ShowWindow(hwnd, 9)
        fg = u.GetForegroundWindow()
        tid_fg = u.GetWindowThreadProcessId(fg, None) if fg else 0
        tid_me = K32.GetCurrentThreadId()
        attached = False
        if tid_fg and tid_fg != tid_me:
            attached = bool(u.AttachThreadInput(tid_me, tid_fg, True))
        u.BringWindowToTop(hwnd)
        force_foreground(hwnd)
        u.SetFocus(hwnd)
        if attached:
            u.AttachThreadInput(tid_me, tid_fg, False)
        time.sleep(0.05)
        return u.GetForegroundWindow() == hwnd
    except Exception as ex:
        plog("focus error " + str(ex))
        return False


def press(vk, ms):
    _send(vk, False)
    time.sleep(ms / 1000.0)
    _send(vk, True)


def hold(vk):
    _send(vk, False)


def release(vk):
    _send(vk, True)


def wrap(a):
    return ((a + 540) % 360) - 180


def unit(v):
    n = math.hypot(v[0], v[1])
    if n < 1e-6:
        return None
    return (v[0] / n, v[1] / n)


def rot90(v):
    # clockwise in screen coords (x right, y down)
    return (-v[1], v[0])


def main():
    global KEYS
    KEYS = load_keys()
    load_feats()
    hwnd = find_window()
    if not hwnd:
        plog("no window")
        return
    REQ_PATHS = [os.path.join(ROOT, "track_request.json"),
                 os.path.join(ROOT, "dist", "overlay", "track_request.json")]
    plog("pilot v7 ready")
    print("pilot v7 ready")

    calib = None
    fwd = None
    ticks = 0
    last_pos = None
    stuck = 0

    def stop(reason):
        plog("finish " + reason)
        try:
            os.remove(req_path)
        except Exception:
            pass

    def pos_now():
        img = capture(hwnd)
        if calib is None:
            return None
        res = match_at(img, calib[0], calib[1], calib[2], calib[3])
        if res is None:
            return None
        return (res[1], res[2])

    def probe_fwd():
        a = pos_now()
        if a is None:
            return None
        press(KEYS["forward"], 220)
        time.sleep(0.15)
        b = pos_now()
        if b is None:
            return None
        return unit((b[0] - a[0], b[1] - a[1]))

    while True:
        req_path = REQ_PATHS[1] if os.path.exists(REQ_PATHS[1]) else REQ_PATHS[0]
        if not os.path.exists(req_path):
            time.sleep(0.2)
            calib = None
            fwd = None
            continue
        try:
            req = json.load(open(req_path, encoding="utf-8-sig"))
        except Exception as ex:
            plog("req read failed " + str(ex))
            time.sleep(0.2)
            continue
        if time.time() - float(req.get("ts", 0)) > 25:
            stop("stale")
            continue
        key = str(req.get("map", "200"))
        if key not in FEATS:
            stop("map missing")
            continue
        tx, ty = float(req["x"]), float(req["y"])
        plog("req start")

        img = capture(hwnd)
        if calib is None:
            c = calibrate(img, key)
            if c is None:
                plog("calibrate fail")
                time.sleep(0.4)
                continue
            calib = (c[3], c[4], c[5], c[6])
            plog("calib %.0f,%.0f r%.0f" % (calib[0], calib[1], calib[2]))
            fwd = None
            continue

        p0 = pos_now()
        if p0 is None:
            calib = None
            continue
        x, y = p0
        dist = math.hypot(tx - x, ty - y)
        if dist < 5:
            stop("arrived")
            continue

        if last_pos is not None and math.hypot(x - last_pos[0], y - last_pos[1]) < 1.2:
            stuck += 1
        else:
            stuck = 0
        last_pos = (x, y)

        if fwd is None:
            fwd = probe_fwd()
            if fwd is None:
                continue
            plog("fwd %.2f,%.2f" % fwd)
            continue

        d = unit((tx - x, ty - y))
        if d is None:
            continue
        # angle between target direction and forward vector
        dot = max(-1.0, min(1.0, d[0] * fwd[0] + d[1] * fwd[1]))
        ang = math.degrees(math.acos(dot))
        cross = fwd[0] * d[1] - fwd[1] * d[0]
        if ang < 50:
            k1 = "forward"
        elif ang > 130:
            k1 = "back"
        elif cross > 0:
            k1 = "right"
        else:
            k1 = "left"

        if stuck >= 3:
            k1 = "right" if cross > 0 else "left"
            plog("stuck -> " + k1)
            stuck = 0

        plog("tick%d pos %.0f,%.0f dist %.0f ang %.0f cross %.2f key %s" % (ticks, x, y, dist, ang, cross, k1))
        ticks += 1
        if ticks % 5 == 0:
            calib = None
        if stuck >= 2:
            calib = None
        press(KEYS.get(k1, KEYS["forward"]), 420)
        time.sleep(0.15)

        if ticks % 5 == 0:
            nf = probe_fwd()
            if nf is not None:
                fwd = nf
                plog("fwd refresh %.2f,%.2f" % fwd)


if __name__ == "__main__":
    main()
