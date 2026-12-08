using System;

namespace MapApp;

/// <summary>「还没有定位上」引导框的放行判定（纯函数，便于快测）。
///
/// 切场景黑屏、切窗口、小地图被盖住、窗口缩放都会让定位器短暂丢失；这些过渡态
/// 不该弹框——用户正在做别的事，弹出来只会打断。窗口找不到/窗口失效也不用弹，
/// 状态条上已经写着「未找到游戏窗口 · 点击选择」，用户一看就能自己处理。
/// 只有「画面抓到了却认不出小地图」这一种——多半是窗口选错了——才值得弹一次。</summary>
public static class LocGuideGate
{
    /// <summary>值得弹框的原因：抓到了画面但认不出小地图（多半窗口选错）。</summary>
    public static bool IsActionable(string? why) => why == "nofix";

    /// <summary>该不该弹。done=本次启动已弹过；quietUntil=刚选完窗口的缓冲期截止时间。</summary>
    public static bool ShouldShow(bool done, DateTime now, DateTime lostAt, string? why,
                                  DateTime quietUntil, double needSeconds = 15.0)
    {
        if (done || lostAt == DateTime.MinValue) return false;
        if (now < quietUntil) return false;        // 刚选过窗口/刚重识别：给定位器留缓冲
        if (!IsActionable(why)) return false;      // 过渡态、窗口没了，都只留状态条文案
        return (now - lostAt).TotalSeconds >= needSeconds;
    }
}