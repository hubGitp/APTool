using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace XingYuan.Core.Hosting;

/// <summary>
/// 一次运行期绑定的窗口身份：句柄单独不可信（游戏重启后句柄会被复用），
/// 所以身份是「句柄 + 进程号 + 进程创建时间」的组合。三者任一变化即视为换了窗口。
/// </summary>
public sealed record BoundWindow(long Handle, int ProcessId, long ProcessStartUtcTicks, string Title)
{
    /// <summary>进程创建时间（UTC）。存 ticks 而不是 DateTime：序列化不吃时区，比较也不受本地时区影响。</summary>
    [JsonIgnore] // 派生值：只是 ticks 的另一种写法，落盘会让同一事实存两遍
    public DateTime ProcessStartUtc => new(ProcessStartUtcTicks, DateTimeKind.Utc);


    /// <summary>两个身份是不是同一个窗口（句柄复用的判据）。</summary>
    public bool SameAs(BoundWindow? other)
        => other is not null
           && other.Handle == Handle
           && other.ProcessId == ProcessId
           && other.ProcessStartUtcTicks == ProcessStartUtcTicks;

    public override string ToString()
        => $"0x{Handle:X} pid={ProcessId} start={ProcessStartUtc:yyyy-MM-dd HH:mm:ss}";
}

/// <summary>
/// 一个账号档案。只存「本机怎么找它」的信息：随机档案 ID、用户自己起的标签、绑定的服区与窗口。
/// <para>
/// 硬规则：**绝不在档案里存游戏账号、密码、令牌或角色名**——那些既不该落盘，也不该进日志；
/// 标签是用户手输的显示名，允许重名（重名不影响隔离，隔离靠 <see cref="AccountId"/>）。
/// </para>
/// </summary>
public sealed record AccountProfile(
    string AccountId,
    string Label,
    string RegionId,
    BoundWindow? Binding,
    long Generation,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    /// <summary>默认档案标记：映射到原有数据目录，升级不搬库。</summary>
    public bool IsDefault => string.Equals(AccountId, AccountPaths.DefaultAccountId, StringComparison.Ordinal);

    /// <summary>作用域。档案只记「当前服区」，业务数据按它分流。</summary>
    public AccountScope Scope => new(AccountId, RegionId);

    /// <summary>换标签，返回新实例（注册表整体是不可变记录，改一处不要就地改）。</summary>
    public AccountProfile WithLabel(string label, DateTimeOffset now)
        => this with { Label = label, UpdatedAt = now };

    /// <summary>换服区：换服区等于换一份业务数据，代次跟着加一，旧代次的回包一律作废。</summary>
    public AccountProfile WithRegion(string regionId, DateTimeOffset now)
        => this with { RegionId = regionId, Generation = Generation + 1, UpdatedAt = now };
}

/// <summary>
/// 档案字段的校验规则（fail-closed）。注册表与界面共用同一套，避免两边各写一种「看起来还行」。
/// </summary>
public static class AccountProfileRules
{
    /// <summary>标签最大长度：界面一行放得下，也挡住把整段日志粘进来。</summary>
    public const int MaxLabelLength = 24;

    private static readonly Regex LabelPattern = new(@"^[^\p{Cc}]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>校验标签；合法返回 <c>null</c>，否则返回具名原因。</summary>
    public static string? LabelReason(string? label)
    {
        var value = (label ?? string.Empty).Trim();
        if (value.Length == 0) return "label-empty";
        if (value.Length > MaxLabelLength) return "label-too-long";
        // 控制字符（含换行、制表）会把界面排版和日志行冲坏
        if (!LabelPattern.IsMatch(value)) return "label-invalid";
        return null;
    }

    /// <summary>校验服区；合法返回 <c>null</c>，否则返回 <c>region-invalid</c>。</summary>
    public static string? RegionReason(string? regionId)
    {
        try
        {
            AccountPaths.Create(AccountPaths.DefaultAccountId, regionId);
            return null;
        }
        catch (AccountScopeException ex)
        {
            return ex.Reason;
        }
    }

    /// <summary>校验档案 ID（默认档案或 8–32 位小写十六进制 / 字母数字）；合法返回 <c>null</c>。</summary>
    public static string? AccountReason(string? accountId)
    {
        try
        {
            AccountPaths.Create(accountId, "asia");
            return null;
        }
        catch (AccountScopeException ex)
        {
            return ex.Reason;
        }
    }
}
