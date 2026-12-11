using System.Globalization;

namespace XingYuan.Core.Tasks;

/// <summary>
/// 日常领取的四个分区。分区的顺序就是执行顺序：先登录、再领奖、再看邮件、最后逛商城。
///
/// <para>
/// 为什么分区而不是「清单里每一项」：没有 OCR 就分不出「第 3 个红点」和「第 4 个红点」，
/// 硬按项去重只会编出一个假身份。收窄到分区粒度后，台账能保证的事只有一件——
/// 「今天这一块整体点过了」，这也是唯一能真实验证的口径（连续 3 天不重复领取）。
/// </para>
/// </summary>
public static class DailySections
{
    public const string Login = "login";
    public const string Reward = "reward";
    public const string Mail = "mail";
    public const string Shop = "shop";

    /// <summary>登录段的台账项名：点「进入游戏」。</summary>
    public const string LoginItem = "enter";

    /// <summary>其余分区的台账项名：整块只记一笔。</summary>
    public const string ClaimItem = "claim";

    public static readonly IReadOnlyList<string> All = [Login, Reward, Mail, Shop];

    public static bool IsKnown(string? section)
    {
        foreach (var known in All)
        {
            if (string.Equals(known, section, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    public static string ItemOf(string section) =>
        string.Equals(section, Login, StringComparison.Ordinal) ? LoginItem : ClaimItem;

    /// <summary>
    /// 解析 <c>sections</c> 参数（逗号或空格分隔，缺省是全部）。返回结果一律按
    /// <see cref="All"/> 的顺序，这样两次运行的执行顺序一致、日志可比对。
    /// </summary>
    public static bool TryParse(string? text, out IReadOnlyList<string> sections, out string? error)
    {
        error = null;
        sections = All;

        if (string.IsNullOrWhiteSpace(text)) return true;

        var picked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in text.Split([',', '，', ' ', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            var value = raw.Trim().ToLowerInvariant();
            if (!IsKnown(value))
            {
                error = $"section-invalid:{value}";
                return false;
            }

            picked.Add(value);
        }

        if (picked.Count == 0)
        {
            error = "section-invalid:empty";
            return false;
        }

        sections = [.. All.Where(picked.Contains)];
        return true;
    }
}

/// <summary>日期口径：每天 <see cref="ResetHour"/> 点翻篇，不是零点。</summary>
public static class DailyClock
{
    /// <summary>
    /// 台账里的日期键。凌晨 4 点重置的理由很实在：0–4 点是跨夜挂机最常见的时段，
    /// 按零点翻篇会让「昨天 23:50 跑过」和「今天 00:10 又跑」变成两次真领取。
    /// </summary>
    public static string DateKey(DateTimeOffset now, int resetHour) =>
        now.AddHours(-Math.Clamp(resetHour, 0, 23)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

/// <summary>
/// 去重判据。两条都算「领过」：
/// <list type="number">
/// <item>日期键等于今天（当天领过）；</item>
/// <item>距今不超过 <see cref="DailyLimits.GuardHours"/> 小时（跨重置点护栏）。</item>
/// </list>
/// 台账写失败的项不会有记录，靠 <c>DailyClaimLog</c> 的先写后点保证不会漏。
/// </summary>
public static class DailyLedgerQuery
{
    public static bool IsClaimed(
        IReadOnlyList<Storage.DailyEntry> entries,
        string section,
        string item,
        string dateKey,
        long nowTicks,
        int guardHours)
    {
        var guardTicks = guardHours * TimeSpan.TicksPerHour;
        foreach (var entry in entries)
        {
            if (!string.Equals(entry.Section, section, StringComparison.Ordinal)) continue;
            if (!string.Equals(entry.Item, item, StringComparison.Ordinal)) continue;
            if (string.Equals(entry.Date, dateKey, StringComparison.Ordinal)) return true;

            var age = nowTicks - entry.AtTicks;
            // 时钟被往回调过（age < 0）时按「领过」处理：宁可少领一天，也不重复领取。
            if (age <= guardTicks) return true;
        }

        return false;
    }
}

/// <summary>
/// 日常领取的确定性参数。全部是「等多久算超时」的闸门，没有随机、没有自适应：
/// 真机上一页最多 3 秒能翻完，等太久只会在卡住的弹窗上耗掉整轮预算。
/// </summary>
public sealed record DailyLimits(
    int ClickDelayMs = 600,
    int PageWaitMs = 8000,
    int ClaimSettleMs = 3000,
    int CloseWaitMs = 5000,
    int MaxPopups = 6,
    int MaxClicksPerSection = 12,
    int GuardHours = 20,
    int ResetHour = 4,
    // 登录段单独一个上限：开游戏本体要一两分钟，用 pageWaitMs 会当场判死。
    int LoginWaitMs = 180_000)
{
    /// <summary>点击冷却下限：一次点击到下一次至少 350ms，低于它游戏会吞点击。</summary>
    public const int MinClickDelayMs = 350;

    public const int MinPageWaitMs = 2000;

    public const int MinSettleMs = 1000;

    /// <summary>校验失败时给出 <c>config-invalid:&lt;字段&gt;</c>，模块直接当失败理由用。</summary>
    public bool TryValidate(out string? error)
    {
        if (ClickDelayMs < MinClickDelayMs || ClickDelayMs > 10_000) return Fail("clickDelayMs", out error);
        if (PageWaitMs < MinPageWaitMs || PageWaitMs > 120_000) return Fail("pageWaitMs", out error);
        if (ClaimSettleMs < MinSettleMs || ClaimSettleMs > 60_000) return Fail("claimSettleMs", out error);
        if (CloseWaitMs < MinSettleMs || CloseWaitMs > 60_000) return Fail("closeWaitMs", out error);
        // 0 次等于「登录公告一出现就判死整轮」；1 次等于「点掉那一记、等弹窗淡出（200–300ms）
        // 就撞上 popup-stuck」——都不是能力而是坑。最小可用值是「点一次 + 补点一次」。
        if (MaxPopups is < 2 or > 20) return Fail("maxPopups", out error);
        if (MaxClicksPerSection is < 1 or > 40) return Fail("maxClicksPerSection", out error);
        if (GuardHours is < 0 or > 48) return Fail("guardHours", out error);
        if (ResetHour is < 0 or > 23) return Fail("resetHour", out error);
        if (LoginWaitMs is < 5_000 or > 1_800_000) return Fail("loginWaitMs", out error);

        error = null;
        return true;
    }

    /// <summary>
    /// 一轮最坏情况下内置闸门的总预算（毫秒）：登录段 + 每个分区的等入口/等页面/结算/关页/点击冷却。
    /// 外层步超时（<c>TaskRunner</c> 的 CancelAfter）必须比它更宽，否则框架会在 runner 收尾前取消，
    /// 收场是裸 <c>timeout</c>、连 <c>daily.summary</c> 都写不出来。
    /// </summary>
    public long MinimumStepTimeoutMs =>
        (long)LoginWaitMs
        + 30_000                                    // 启动与加载页余量
        + SectionBudgetMs * DailySections.All.Count;

    private long SectionBudgetMs =>
        (long)PageWaitMs * 2                        // 等入口 + 等页面各一次
        + ClaimSettleMs
        + CloseWaitMs
        + ((long)MaxClicksPerSection + MaxPopups) * ClickDelayMs;

    private static bool Fail(string field, out string? error)
    {
        error = $"config-invalid:{field}";
        return false;
    }
}
