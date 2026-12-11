using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace XingYuan.Core.Hosting;

/// <summary>
/// 档案与服区的作用域（P3 总纲 §二：业务数据按「档案 ID + 服区 ID」隔离）。
/// <para>
/// 档案 ID 由本机随机生成（16 位小写十六进制），不把昵称或角色名放进目录；
/// 服区 ID 归一化为小写短横线串。默认档案的 ID 是 <see cref="AccountPaths.DefaultAccountId"/>，
/// 它映射到原有数据目录，所以升级不会搬库。
/// </para>
/// </summary>
public readonly record struct AccountScope(string AccountId, string RegionId);

/// <summary>作用域解析失败。带具名原因，调用方直接进状态或日志，不做字符串猜测。</summary>
public sealed class AccountScopeException(string reason, string message) : Exception(message)
{
    /// <summary>具名原因：<c>account-invalid</c> / <c>region-invalid</c> / <c>kind-invalid</c>。</summary>
    public string Reason { get; } = reason;
}

/// <summary>
/// 档案 → 目录 → 业务库文件的唯一换算入口（3-6 的路径契约）。
/// <para>
/// 三条硬规则写在这里，散到各处就一定会漂移：
/// 1. 默认档案直接落在 <see cref="DataDirectory.Official"/>，业务库放它的 <c>business/&lt;服区&gt;/</c> 子目录，
///    既不搬库也不与运行台账 <c>runs.db</c> 混放；
/// 2. 非默认档案落在 <c>worker/accounts/&lt;档案 ID&gt;</c>，一个档案一套目录、一套库；
/// 3. 所有拼接前先过校验，非法 ID 一律抛具名异常——绝不允许靠“看起来还行”拼出一条路径。
/// </para>
/// </summary>
public static class AccountPaths
{
    /// <summary>默认档案 ID：映射到原有数据目录。长度刻意与随机 ID 不同，便于一眼分辨。</summary>
    public const string DefaultAccountId = "default";

    /// <summary>业务库在作用域目录下的固定子目录名。</summary>
    public const string BusinessFolderName = "business";

    private static readonly Regex AccountPattern = new("^[a-z0-9]{8,32}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex RegionPattern = new("^[a-z0-9][a-z0-9-]{1,31}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex KindPattern = new("^[a-z]{2,16}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> ReservedNames = BuildReservedNames();

    private static string? _productRootOverride;

    /// <summary>产品根目录。生产环境是 <c>%LOCALAPPDATA%\XingYuan</c>，测试可以用 <see cref="UseProductRoot"/> 换走。</summary>
    public static string ProductRoot => _productRootOverride ?? DataDirectory.ProductRoot;

    /// <summary>正式数据目录（与 <see cref="DataDirectory.Official"/> 同值，未覆盖时）。</summary>
    public static string Official => Path.Combine(ProductRoot, "worker");

    /// <summary>非默认档案的公共父目录。</summary>
    public static string AccountsRoot => Path.Combine(Official, "accounts");

    /// <summary>
    /// 测试与自检专用：把产品根换到临时目录（<c>null</c> 恢复默认）。
    /// 只影响本组件的路径换算，不碰 <see cref="DataDirectory"/>，运行台账照旧。
    /// </summary>
    public static void UseProductRoot(string? productRoot)
        => _productRootOverride = string.IsNullOrWhiteSpace(productRoot) ? null : Path.GetFullPath(productRoot);

    /// <summary>生成新的档案 ID：8 字节随机数的 16 位小写十六进制。</summary>
    public static string NewAccountId()
        => Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

    /// <summary>解析并归一化作用域；非法值抛 <see cref="AccountScopeException"/>。</summary>
    public static AccountScope Create(string? accountId, string? regionId)
        => new(NormalizeAccount(accountId), NormalizeRegion(regionId));

    /// <summary>作用域根目录（默认档案 = 正式数据目录）。</summary>
    public static string Root(AccountScope scope)
    {
        var account = NormalizeAccount(scope.AccountId);
        // 服区必须在根目录换算时也校验：只传档案不走 <see cref="Create"/> 的调用点不该绕过检查。
        _ = NormalizeRegion(scope.RegionId);
        return string.Equals(account, DefaultAccountId, StringComparison.Ordinal)
            ? Official
            : Path.Combine(AccountsRoot, account);
    }

    /// <summary>业务库目录：<c>&lt;根&gt;/business/&lt;服区&gt;</c>。</summary>
    public static string BusinessDirectory(AccountScope scope)
        => Path.Combine(Root(scope), BusinessFolderName, NormalizeRegion(scope.RegionId));

    /// <summary>某个业务库的完整路径（<c>&lt;业务目录&gt;/&lt;kind&gt;.db</c>）。</summary>
    public static string DatabasePath(AccountScope scope, string kind)
    {
        if (kind is null || !KindPattern.IsMatch(kind))
        {
            throw new AccountScopeException("kind-invalid", $"业务库种类不合法：{kind}");
        }

        return Path.Combine(BusinessDirectory(scope), kind + ".db");
    }

    /// <summary>两个作用域是不是同一份业务数据（比规范化后的完整路径，不比字符串拼接结果）。</summary>
    public static bool IsSameScope(AccountScope left, AccountScope right)
        => string.Equals(BusinessDirectory(left), BusinessDirectory(right), StringComparison.OrdinalIgnoreCase);

    private static string NormalizeAccount(string? accountId)
    {
        var value = (accountId ?? string.Empty).Trim();
        if (string.Equals(value, DefaultAccountId, StringComparison.Ordinal)) return DefaultAccountId;
        if (!AccountPattern.IsMatch(value) || ReservedNames.Contains(value))
        {
            throw new AccountScopeException("account-invalid", $"档案 ID 不合法：{accountId}");
        }

        return value;
    }

    private static string NormalizeRegion(string? regionId)
    {
        var value = (regionId ?? string.Empty).Trim().ToLowerInvariant();
        if (!RegionPattern.IsMatch(value) || ReservedNames.Contains(value))
        {
            throw new AccountScopeException("region-invalid", $"服区 ID 不合法：{regionId}");
        }

        return value;
    }

    /// <summary>Windows 保留设备名：它们即便当目录名也会被系统当设备处理，必须先挡在路径之外。</summary>
    private static HashSet<string> BuildReservedNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "con", "prn", "aux", "nul" };
        for (var i = 1; i <= 9; i++)
        {
            names.Add($"com{i}");
            names.Add($"lpt{i}");
        }

        return names;
    }
}
