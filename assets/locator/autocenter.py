# -*- coding: utf-8 -*-
"""小地图圆心的自动定心：时机、自检与回退都收在这里，navpos3 只负责问一句。

为什么要定心：云游戏（浏览器里套一层页面）会把画布连同小地图整体往下推，标定值
是在没有页头的情况下取的，一抓就偏——真机实测偏 70 多像素，整块小地图下半截才进框。

为什么要自检又能回退：定心靠圆盘检测，偶尔会认到任务追踪面板之类的浅色圆块。
认错了必须退得回来，否则一直顶着错的圆心；但退的目标不能是标定值（它本来就抓不准），
所以优先退到「上一次真正锁上图时的圆心」。
"""
import time

_r = lambda c: "%d %d %d" % (round(c[0]), round(c[1]), round(c[2]))  # noqa: E731


class Centering:
    # 首次锁图要么过 0.62 的重锁门槛，要么连续 3 帧同点确认，中间还有 0.5 秒退避。
    # 自检窗口给 3 秒根本不够：刚接近成功就被拉回旧圆心，等于永远锁不上
    # （真机表现是「抓到画面但没认出小地图」，ok 帧率不到 1%）。给 10 秒。
    CHECK_S = 10.0
    # 两次定心之间的间隔：首次锁图要连好几帧，中间别再换圆心，换了等于重新开始。
    GAP_S = 12.0
    # 刚开始空等的头一两秒先按标定试，别急着挪。
    WARMUP_S = 2.0

    def __init__(self, calib, now=None):
        self.calib = tuple(calib)          # 标定值：定心只在它附近找，不许被自己带跑
        self.center = self.calib           # 当前这一帧用的圆心
        self.ok_center = None              # 上一次锁图成功时的圆心
        self.unlocked_since = time.time() if now is None else now   # 上次锁上图的时刻
        self.try_t = 0.0                   # 上次试探圆心的时刻，用来自检
        self.next_t = 0.0                  # 下一次允许定心的时刻

    def on_ok(self, center):
        """采信一帧之后调：记下这个圆心，掉锁回退时优先回到它。"""
        self.ok_center = tuple(center)

    def begin(self, now, locked, has_pos):
        """每帧开头调。返回这一帧该用的圆心；已经锁上图就重置计时。"""
        if locked:                          # 锁着图说明标定没坏，不许动圆心
            self.unlocked_since, self.try_t = now, 0.0
            return self.center
        # 两种「该回退了」：试过圆心之后 10 秒仍锁不上；或者超过 10 秒连位置都没有。
        tried = self.try_t and now - self.try_t > self.CHECK_S
        starved = not has_pos and now - self.unlocked_since > self.CHECK_S
        target = self.ok_center or self.calib
        if (tried or starved) and self.center != target:
            self.try_t = 0.0
            self.next_t = now + self.GAP_S
            print("minimap auto-center revert", _r(self.center), "back to", _r(target), flush=True)
            self.center = target
        return self.center

    def maybe(self, now, cr, grab_rect, hunt_center, enabled=True):
        """该定心就定一次，返回新圆心；不满足条件返回 None，调用方保持原样。"""
        if not enabled or now < self.next_t or now - self.unlocked_since < self.WARMUP_S:
            return None
        self.next_t, self.try_t = now + self.GAP_S, now
        got = hunt_center(cr, grab_rect, self.calib)   # 提示点恒定用标定值，认错也不会越带越远
        if not got:
            return None
        got = tuple(got)
        print("minimap auto-center", _r(got), "was", _r(self.center), flush=True)
        self.center = got
        self.unlocked_since = now           # 自检的 10 秒从定心这一刻重新算
        return got