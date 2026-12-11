using XingYuan.Core.Frames;
using XingYuan.Core.Vision;

namespace XingYuan.Core.Tasks;

/// <summary>
/// 登录 / 领奖 / 邮件 / 商城的确定性状态机：判据只有「模板分数 + 台账 + 时钟」，没有随机、没有 OCR。
/// <para>
/// 弹窗永远优先（公告/登录奖励盖在页面上，不先关掉，后面的入口和按钮全都点不到）；每个分区走
/// <c>Open → Page → Claim → Close</c>，每段独立等待上限，超时带具名理由失败；台账判据在点击之前
/// （今天领过就整块跳过，没领过先落盘意图再点）；<c>*.empty</c> 命中算正常收工；商城只点标定过的
/// 免费领取按钮，识别不到就失败退出——永不购买。
/// </para>
/// <para>
/// 台账读写抛 <see cref="DailyDataException"/> 时不吞：模块接住后整轮失败。理由很直接——不知道今天
/// 领过没有就点下去，等于在赌重复领取。
/// </para>
/// </summary>
public sealed class DailyRunner
{
    /// <summary>同一分区的领取最多点 3 次：第一次 + 两次补点，再多就是在刷一个坏了的面板。</summary>
    public const int MaxClaimClicks = 3;

    private enum Stage { Next, Login, Open, Page, Claim, Close }

    private const long NeverClicked = long.MinValue / 2;

    private readonly DailyControls _controls;
    private readonly IDailyClaimLog _log;
    private readonly DailyLimits _limits;
    private readonly IReadOnlyList<string> _sections;

    private int _index = -1;
    private Stage _stage = Stage.Next;
    private long _stageTicks;
    private long _lastClickTicks = NeverClicked;
    private long _claimTicks;
    private int _sectionClicks;
    private int _claimClicks;
    private int _closeClicks;
    private int _popups;
    private bool _claimedClick;
    private bool _finished;
    private string _finishReason = "running";
    private long _idleTicks;

    public DailyRunner(DailyControls controls, IDailyClaimLog log, DailyLimits limits, IReadOnlyList<string> sections)
    {
        _controls = controls;
        _log = log;
        _limits = limits;
        _sections = sections;
    }

    public int Clicks { get; private set; }
    public int Popups { get; private set; }
    public int Claimed { get; private set; }
    public int Empty { get; private set; }
    public int Skipped { get; private set; }
    public bool Finished => _finished;
    public string FinishReason => _finishReason;

    public string? CurrentSection => _index >= 0 && _index < _sections.Count ? _sections[_index] : null;

    /// <summary>收尾时写进日志的一行汇总（断言与真机核对都读这一行）。</summary>
    public string Summary =>
        $"daily.summary sections={_sections.Count} claimed={Claimed} empty={Empty} skipped={Skipped} " +
        $"clicks={Clicks} popups={Popups} reason={(_finished ? _finishReason : "running")}";

    /// <summary>
    /// 记一段「停摆」：暂停、中断闸门关闭、取不到帧的等待。这段时间不推进状态机时钟——
    /// 不扣的话，恢复后第一帧就超过阶段闸门，整轮被误判成 daily-entry-missing / page-unreachable。
    /// </summary>
    public void AddIdleTicks(long ticks)
    {
        if (ticks > 0) _idleTicks += ticks;
    }

    /// <summary>
    /// 毫秒口径的重载。模块侧手里是 <c>Environment.TickCount64</c> 的毫秒差，换算（×10000）只留这一处：
    /// 两边各写一遍时写错一个零，冒烟里“暂停后照常继续”照样能过。
    /// </summary>
    public void AddIdleMs(long ms) => AddIdleTicks(ms * TimeSpan.TicksPerMillisecond);

    public DailyTick Tick(FrameBuffer frame, long nowTicks, Action<Vec2>? click = null)
    {
        if (_finished) return DailyTick.Finish(_finishReason);

        // 停摆时间（暂停/中断/没帧）不推进状态机时钟，否则「暂停 30 秒再恢复」当场超过阶段预算。
        nowTicks -= _idleTicks;

        var probe = _controls.Probe(frame);

        // 弹窗优先。上限按分区计（每个分区重新归零）：同一个卡死的弹窗最多吃掉 6 次点击，
        // 而「一轮里先后关掉 7 个不同弹窗」是正常情况，不能算卡住。
        if (probe.Control(DailyControls.PopupClose) is { Hit: true } popup)
        {
            if (_popups >= _limits.MaxPopups) return Fail(CurrentSection ?? "none", $"popup-stuck:{CurrentSection ?? "none"}");
            var clicked = TryClick(DailyControls.PopupClose, popup.Click, nowTicks, "popup", click, popupClick: true);
            return clicked ?? DailyTick.Wait("cooldown", CurrentSection);
        }

        if (_stage == Stage.Next) return MoveNext(nowTicks);

        var section = CurrentSection!;
        return _stage switch
        {
            Stage.Login => TickLogin(probe, section, nowTicks, click),
            Stage.Open => TickOpen(probe, section, nowTicks, click),
            Stage.Page => TickPage(probe, section, nowTicks, click),
            Stage.Claim => TickClaim(probe, section, nowTicks, click),
            _ => TickClose(probe, section, nowTicks, click),
        };
    }

    private DailyTick TickLogin(DailyProbe probe, string section, long nowTicks, Action<Vec2>? click)
    {
        // 「已进游戏」的唯一证据是 HUD 常驻元素：登录卡消失不等于进游戏（中间还有加载页）。
        if (probe.Hit(DailyControls.HudAnchor))
        {
            _log.MarkDone(section);
            return Next(section, "entered");
        }

        if (Elapsed(nowTicks) > MsToTicks(_limits.LoginWaitMs)) return Fail(section, "scene-unexpected:login");

        if (probe.Control(DailyControls.LoginEnter) is { Hit: true } enter && _sectionClicks < _limits.MaxClicksPerSection)
        {
            var tick = TryClick(DailyControls.LoginEnter, enter.Click, nowTicks, "enter", click, popupClick: false);
            return tick ?? DailyTick.Wait("cooldown", section);
        }

        // 入口还在但已点满上限仍进不去：不再空等到外层超时，直接给具名理由。
        if (probe.Control(DailyControls.LoginEnter) is { Hit: true }) return Fail(section, "scene-unexpected:login");

        return DailyTick.Wait("login-wait", section);
    }

    private DailyTick TickOpen(DailyProbe probe, string section, long nowTicks, Action<Vec2>? click)
    {
        if (probe.Hit(DailyControls.PageOf(section))) return EnterStage(Stage.Claim, nowTicks, section, "page-open");

        if (probe.Control(DailyControls.OpenOf(section)) is { Hit: true } open && _sectionClicks < _limits.MaxClicksPerSection)
        {
            var tick = TryClick(DailyControls.OpenOf(section), open.Click, nowTicks, "open", click, popupClick: false);
            if (tick is null) return DailyTick.Wait("cooldown", section);

            // 点过入口就进「等页面」态：下一帧仍看不到页面能补点一次入口，也能在超时时报 page-unreachable。
            _stage = Stage.Page;
            _stageTicks = nowTicks;
            return tick;
        }

        if (Elapsed(nowTicks) > MsToTicks(_limits.PageWaitMs)) return Fail(section, $"daily-entry-missing:{section}");
        return DailyTick.Wait("entry-wait", section);
    }

    private DailyTick TickPage(DailyProbe probe, string section, long nowTicks, Action<Vec2>? click)
    {
        // 页面锚点命中、或领取按钮已经出现（页面开了但顶栏被挡住）都算页面到位。
        if (probe.Hit(DailyControls.PageOf(section)) ||
            probe.Control(DailyControls.ClaimOf(section)) is { Hit: true })
        {
            return EnterStage(Stage.Claim, nowTicks, section, "page-open");
        }

        // 页面没开、入口还在：允许再点一次入口（点偏、被弹窗吃掉都会走到这里）。
        if (probe.Control(DailyControls.OpenOf(section)) is { Hit: true } open && _sectionClicks < _limits.MaxClicksPerSection)
        {
            var tick = TryClick(DailyControls.OpenOf(section), open.Click, nowTicks, "open-retry", click, popupClick: false);
            return tick ?? DailyTick.Wait("cooldown", section);
        }

        if (Elapsed(nowTicks) > MsToTicks(_limits.PageWaitMs)) return Fail(section, $"page-unreachable:{section}");
        return DailyTick.Wait("page-wait", section);
    }

    private DailyTick TickClaim(DailyProbe probe, string section, long nowTicks, Action<Vec2>? click)
    {
        if (probe.Hit(DailyControls.EmptyOf(section)))
        {
            _log.MarkDone(section);
            Empty++;
            return Next(section, $"empty:{section}");
        }

        if (probe.Control(DailyControls.ClaimOf(section)) is { Hit: true } claim)
        {
            if (!_claimedClick)
            {
                // 今天领过就整块跳过：这是「连续 3 天不重复领取」的唯一开关。
                if (_log.IsClaimed(section))
                {
                    Skipped++;
                    return Next(section, $"already-claimed:{section}");
                }

                // 先落盘再点：写不下去就抛，调用方判 daily-ledger-*，一次都不点。
                _log.MarkIntent(section);
                _claimedClick = true;
                _claimClicks = 0;
                _claimTicks = nowTicks;
            }
            else if (nowTicks - _claimTicks < MsToTicks(_limits.ClaimSettleMs))
            {
                return DailyTick.Wait("claim-settle", section);
            }

            if (_claimClicks >= MaxClaimClicks) return Fail(section, $"claim-unconfirmed:{section}");

            var tick = TryClick(DailyControls.ClaimOf(section), claim.Click, nowTicks, "claim", click, popupClick: false);
            if (tick is null) return DailyTick.Wait("cooldown", section);
            _claimClicks++;
            return tick;
        }

        // 领取按钮不在了：点过就是点成功了（红点消失），没点过则继续等。
        if (_claimedClick)
        {
            _log.MarkDone(section);
            Claimed++;
            return EnterStage(Stage.Close, nowTicks, section, $"claimed:{section}");
        }

        if (Elapsed(nowTicks) > MsToTicks(_limits.PageWaitMs)) return Fail(section, $"claim-missing:{section}");
        return DailyTick.Wait("claim-wait", section);
    }

    private DailyTick TickClose(DailyProbe probe, string section, long nowTicks, Action<Vec2>? click)
    {
        if (!probe.Hit(DailyControls.PageOf(section))) return Next(section, $"closed:{section}");

        // 预算已经用尽时不点关闭：领取已经发生，为了关个页面把整轮判失败是本末倒置，
        // 下面那条 close-timeout 就是为这种情况留的良性出口。
        if (probe.Control(DailyControls.CloseControl) is { Hit: true } close && _closeClicks == 0 &&
            _sectionClicks < _limits.MaxClicksPerSection)
        {
            var tick = TryClick(DailyControls.CloseControl, close.Click, nowTicks, "close", click, popupClick: false);
            if (tick is null) return DailyTick.Wait("cooldown", section);
            _closeClicks++;
            return tick;
        }

        // 关不掉不算失败：领取已经发生，为关个页面把整轮判失败是本末倒置。
        // 代价是页面会留给下一个分区——它 8 秒内点不到入口就报 daily-entry-missing，
        // 读到这个理由时先看日志里上一条 close-timeout。
        if (Elapsed(nowTicks) > MsToTicks(_limits.CloseWaitMs)) return Next(section, $"close-timeout:{section}");
        return DailyTick.Wait("close-wait", section);
    }

    private DailyTick EnterStage(Stage stage, long nowTicks, string section, string reason)
    {
        _stage = stage;
        _stageTicks = nowTicks;
        return DailyTick.Advance(section, reason);
    }

    /// <summary>本分区收工，下一 Tick 推进到下一个分区。</summary>
    private DailyTick Next(string section, string reason)
    {
        _popups = 0;
        _stage = Stage.Next;
        return DailyTick.Advance(section, reason);
    }

    private DailyTick MoveNext(long nowTicks)
    {
        _index++;
        if (_index >= _sections.Count)
        {
            _finished = true;
            _finishReason = "done";
            return DailyTick.Finish(_finishReason);
        }

        var section = _sections[_index];
        _stageTicks = nowTicks;
        _sectionClicks = 0;
        _claimClicks = 0;
        _closeClicks = 0;
        _claimedClick = false;
        _popups = 0;

        if (_log.IsClaimed(section))
        {
            Skipped++;
            return DailyTick.Advance(section, $"already-claimed:{section}");
        }

        _stage = string.Equals(section, DailySections.Login, StringComparison.Ordinal) ? Stage.Login : Stage.Open;
        return DailyTick.Advance(section, $"enter:{section}");
    }

    private DailyTick? TryClick(string target, Vec2 point, long nowTicks, string reason, Action<Vec2>? click, bool popupClick)
    {
        if (nowTicks - _lastClickTicks < MsToTicks(_limits.ClickDelayMs)) return null;
        if (!popupClick && _sectionClicks >= _limits.MaxClicksPerSection)
        {
            // 预算按分区计，理由跟着目标走：「入口点不动」和「领取未确认」是两种完全不同的现场。
            var section = CurrentSection ?? "none";
            return Fail(section, $"{reason}-unconfirmed:{section}");
        }

        click?.Invoke(point);
        _lastClickTicks = nowTicks;
        Clicks++;
        if (popupClick)
        {
            Popups++;
            _popups++;
        }
        else
        {
            _sectionClicks++;
        }

        return DailyTick.Click(CurrentSection ?? DailySections.Login, target, point, reason);
    }

    private DailyTick Fail(string section, string reason)
    {
        _finished = true;
        _finishReason = reason;
        return DailyTick.Fail(section, reason);
    }

    private long Elapsed(long nowTicks) => nowTicks - _stageTicks;

    private static long MsToTicks(int ms) => ms * TimeSpan.TicksPerMillisecond;
}

/// <summary>
/// 点击时拿不到新鲜帧（帧池那一槽已经被采集端换掉）。单独一个类型，是为了不靠消息字符串
/// 判断：输入后端抛的其它 <c>InvalidOperationException</c> 才不会被误吞成 <c>no-frame</c>。
/// </summary>
public sealed class StaleFrameException : Exception
{
    public StaleFrameException()
        : base("stale-frame-for-click")
    {
    }
}
