using XingYuan.Core.Frames;
using XingYuan.Core.Vision;

namespace XingYuan.Core.Tasks;

public enum DialogKind
{
    Clicked,
    Waited,
    Finished,
}

/// <summary>一次 Tick 的结论。<see cref="Point"/> 是帧内像素坐标（Clicked 才有）。</summary>
public sealed record DialogTick(DialogKind Kind, string Reason, string? Target = null, Vec2? Point = null)
{
    public static DialogTick Click(string target, Vec2 point, string reason) => new(DialogKind.Clicked, reason, target, point);

    public static DialogTick Wait(string reason) => new(DialogKind.Waited, reason);

    public static DialogTick Finish(string reason) => new(DialogKind.Finished, reason);
}

/// <summary>
/// 剧情跳过与选项确认的确定性状态机。全部判据都来自「模板分数 + 页面指纹 + 时钟」，
/// 没有随机、没有 OCR、不发键盘，只点过阈值的控件：
///
/// <list type="number">
/// <item>优先级 <c>ctl.close</c> &gt; 选项 &gt; <c>ctl.skip</c> &gt; <c>ctl.auto</c>（书页不关，后面的按钮都点不到）；</item>
/// <item>选项页必须连续 2 帧页面指纹一致才点（打字机逐字出现时指纹会抖，抖就等）；</item>
/// <item>同一页在同一代次内只点一次；没生效时隔 <see cref="DialogLimits.RetryMs"/> 补点，最多补 2 次；</item>
/// <item>全局点击冷却 ≥ <see cref="DialogLimits.MinDelayMs"/>；</item>
/// <item>三种正常收工：<c>no-controls</c> / <c>budget</c> / <c>timeout</c>。</item>
/// </list>
/// </summary>
public sealed class DialogRunner
{
    private readonly DialogControls _controls;
    private readonly DialogLimits _limits;
    private readonly DialogChoice _choice;

    private ulong _pageHash;
    private int _clicksOnPage;
    /// <summary>「从没点过」的哨兵：冷却只看时间差，用极小值保证首帧就能点（0 当哨兵会在时钟为 0 时误判）。</summary>
    private const long NeverClicked = long.MinValue / 2;

    private long _lastClickTicks = NeverClicked;
    private long _startTicks = -1;
    private long _lastControlTicks = -1;
    private ulong _settleHash;
    private int _settleCount;

    public DialogRunner(DialogControls controls, DialogLimits limits, DialogChoice choice)
    {
        _controls = controls;
        _limits = limits.Normalized();
        _choice = choice;
    }

    public int Clicks { get; private set; }

    public int Choices { get; private set; }

    public int Pages { get; private set; }

    public bool Finished { get; private set; }

    public string FinishReason { get; private set; } = string.Empty;

    public string Summary =>
        $"dialog.summary clicks={Clicks} choices={Choices} pages={Pages} reason={(Finished ? FinishReason : "running")}";

    /// <summary>中断代次变化时清记忆：不清会把新画面的同页当成「已经点过」整段跳过（1-4 的教训）。</summary>
    public void Reset()
    {
        _pageHash = 0;
        _clicksOnPage = 0;
        _lastClickTicks = NeverClicked;
        _startTicks = -1;
        _lastControlTicks = -1;
        // 稳定计数也要清：留着旧指纹会让恢复后首帧就凑够「连续两帧」，选项的定型闸被跳过（深审 M2）。
        _settleHash = 0;
        _settleCount = 0;
    }

    public DialogTick Tick(FrameBuffer frame, long nowTicks, Action<Vec2>? click = null)
    {
        if (Finished) return DialogTick.Finish(FinishReason);

        if (_startTicks < 0) _startTicks = nowTicks;
        if (_lastControlTicks < 0) _lastControlTicks = nowTicks;

        var probe = _controls.Probe(frame);
        var close = probe.Control(DialogControls.CloseControl);
        var skip = probe.Control(DialogControls.SkipControl);
        var auto = probe.Control(DialogControls.AutoControl);

        // 页面稳定度：连续两帧同一指纹才算「这一页定型了」。
        if (probe.PageHash == _settleHash)
        {
            _settleCount++;
        }
        else
        {
            _settleHash = probe.PageHash;
            _settleCount = 1;
        }

        var hasOption = probe.Options.Count > 0;
        var hasControl = hasOption
            || close is { Hit: true }
            || skip is { Hit: true }
            || auto is { Hit: true };

        if (hasControl)
        {
            _lastControlTicks = nowTicks;
        }

        // 优先级：书页关闭 > 选项 > 跳过 > 自动。先定目标，再统一过闸门。
        string? target = null;
        Vec2 point = default;
        string? fallback = null;

        if (close is { Hit: true } closeHit)
        {
            target = DialogControls.CloseControl;
            point = closeHit.Click;
        }
        else if (hasOption && _settleCount >= 2)
        {
            var option = SelectOption(probe.Options, out var fell);
            fallback = fell;
            target = $"option.row#{option.RowIndex}";
            point = option.FrameCenter(frame.Meta);
        }
        else if (skip is { Hit: true } skipHit)
        {
            target = DialogControls.SkipControl;
            point = skipHit.Click;
        }
        else if (auto is { Hit: true } autoHit)
        {
            target = DialogControls.AutoControl;
            point = autoHit.Click;
        }

        // 时长/预算闸门排在最前：否则「控件在但点不动」「指纹一直抖」这两类等待会把它们挡在后面，
        // 只能等外层 ActionNode 取消，终态被记成框架超时、连 dialog.summary 都不写（深审 M1）。
        if (nowTicks - _startTicks >= MsToTicks(_limits.MaxDurationMs)) return Finish("timeout");
        if (Clicks >= _limits.MaxClicks) return Finish("budget");

        if (target is null)
        {
            // 选项在但页面还在抖：不许点，但也不算「没控件」（否则 6s 后会把选项页当剧情页收工）。
            if (hasOption) return DialogTick.Wait("option-unsettled");
            if (nowTicks - _lastControlTicks >= MsToTicks(_limits.IdleFinishMs)) return Finish("no-controls");
            return DialogTick.Wait("no-control");
        }

        if (nowTicks - _lastClickTicks < MsToTicks(_limits.DelayMs)) return DialogTick.Wait("cooldown");

        var samePage = probe.PageHash == _pageHash;
        if (samePage && _clicksOnPage >= 1 + _limits.MaxRetries)
        {
            // 补点用尽、页面还是这一页：点了没反应。没有这条兜底时这里只会一直等，静止页上要耗到
            // MaxDurationMs（默认 15 分钟）才收工，日志里也看不出“点了没反应”。
            // 计时从最后一次点击算（每次点击都会刷 _lastClickTicks），页面一变就重新计。
            if (nowTicks - _lastClickTicks >= MsToTicks(_limits.ConfirmTimeoutMs)) return Finish("unconfirmed");
            return DialogTick.Wait("page-clicked");
        }
        if (samePage && _clicksOnPage >= 1 && nowTicks - _lastClickTicks < MsToTicks(_limits.RetryMs))
        {
            return DialogTick.Wait("page-clicked");
        }

        // 到这里才真正点：所有闸门都在点击之前，没有「先点再判断」的路径。
        click?.Invoke(point);
        Clicks++;
        if (!samePage)
        {
            _pageHash = probe.PageHash;
            _clicksOnPage = 1;
            Pages++;
        }
        else
        {
            _clicksOnPage++;
        }

        _lastClickTicks = nowTicks;
        if (target.StartsWith("option.row", StringComparison.Ordinal)) Choices++;

        var reason = fallback ?? (samePage ? "retry" : "page");
        return DialogTick.Click(target, point, reason);
    }

    private InteractionCandidate SelectOption(IReadOnlyList<InteractionCandidate> options, out string? fallback)
    {
        fallback = null;
        if (!_choice.UseNth) return options[0];
        if (options.Count >= _choice.Index) return options[_choice.Index - 1];

        // 没有第 N 行：退回第 1 行，但留痕。宁可少点一次，也不猜。
        fallback = "option-fallback";
        return options[0];
    }

    private DialogTick Finish(string reason)
    {
        Finished = true;
        FinishReason = reason;
        return DialogTick.Finish(reason);
    }

    private static long MsToTicks(int ms) => ms * TimeSpan.TicksPerMillisecond;
}
