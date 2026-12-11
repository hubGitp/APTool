using System.Text.Json;
using System.Text.Json.Serialization;
using XingYuan.Core.Logging;

namespace XingYuan.Core.Hosting;

/// <summary>注册表读写失败。带具名原因，调用方直接进界面状态，不做字符串猜测。</summary>
public sealed class AccountRegistryException(string reason, string message, Exception? inner = null)
    : Exception(message, inner)
{
    /// <summary>具名原因，见 <see cref="AccountRegistry"/> 各方法注释。</summary>
    public string Reason { get; } = reason;
}

/// <summary>
/// 注册表的一次快照。注册表整体是不可变的：改一个档案要 <see cref="With(AccountProfile)"/> 出新的，
/// 再 <see cref="AccountRegistry.Save"/> 原子落盘——绝不就地把某一项改掉，否则「保存失败」时内存与磁盘对不上。
/// </summary>
public sealed record AccountRegistryState(
    string Root,
    int Schema,
    IReadOnlyList<AccountProfile> Profiles,
    string? ReadOnlyReason)
{
    /// <summary>只读：库文件比程序新或读不出来，只显示原因、不写回（保护用户原有档案）。</summary>
    public bool ReadOnly => ReadOnlyReason is not null;

    /// <summary>按档案 ID 找；找不到返回 <c>null</c>。</summary>
    public AccountProfile? Find(string? accountId)
        => Profiles.FirstOrDefault(p => string.Equals(p.AccountId, accountId, StringComparison.Ordinal));

    /// <summary>按档案 ID 找，找不到抛 <c>account-missing:&lt;id&gt;</c>。</summary>
    public AccountProfile Require(string? accountId)
        => Find(accountId) ?? throw new AccountRegistryException("account-missing", $"档案不存在：{accountId}");

    /// <summary>替换同 ID 档案，或追加新档案（顺序稳定：默认档案恒在第一位）。</summary>
    public AccountRegistryState With(AccountProfile profile)
    {
        var list = Profiles.Where(p => !string.Equals(p.AccountId, profile.AccountId, StringComparison.Ordinal))
            .Append(profile)
            .OrderBy(p => p.IsDefault ? 0 : 1)
            .ThenBy(p => p.CreatedAt)
            .ToArray();
        return this with { Profiles = list };
    }
}

/// <summary>
/// 档案注册表：<c>&lt;产品根&gt;\profiles.json</c>。
/// <para>
/// 为什么用单个 JSON 而不是每档案一个文件：档案目录要能被「没有库也能列出来」，
/// 而默认档案的目录就是正式数据目录——把档案表写进库文件会让「先建档案再建库」变成循环依赖。
/// </para>
/// <para>
/// 原子写：先写同目录临时文件再 <see cref="File.Move(string,string,bool)"/> 覆盖。
/// 半截 JSON 的后果是「用户的档案全丢了」，这里不接受任何概率。
/// </para>
/// </summary>
public static class AccountRegistry
{
    /// <summary>注册表 schema。往上加字段不升版本；语义变了才升，且旧程序必须只读降级。</summary>
    public const int SchemaVersion = 1;

    /// <summary>注册表文件名。</summary>
    public const string FileName = "profiles.json";

    /// <summary>没有注册表时默认档案的服区。旧版本只有一个数据目录，服区取哪个不影响路径（默认档案映射原目录）。</summary>
    public const string DefaultRegionId = "asia";

    private static readonly JsonSerializerOptions Format = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>注册表文件路径。</summary>
    public static string PathFor(string productRoot) => Path.Combine(productRoot, FileName);

    /// <summary>
    /// 读注册表。**永不抛**：读不出来就返回只读状态 + 具名原因，界面照常能显示「为什么不能用」。
    /// </summary>
    public static AccountRegistryState Load(string productRoot, AgentLog? log = null)
    {
        var root = Path.GetFullPath(productRoot);
        var path = PathFor(root);
        var now = DateTimeOffset.UtcNow;

        if (!File.Exists(path))
        {
            return new AccountRegistryState(root, SchemaVersion, [DefaultProfile(now)], null);
        }

        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Error($"档案注册表读不出来（{Path.GetFileName(path)}）：{ex.Message}，本次只读");
            return new AccountRegistryState(root, SchemaVersion, [DefaultProfile(now)], "account-registry-unreadable");
        }

        FileDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<FileDocument>(text, Format);
        }
        catch (JsonException ex)
        {
            log?.Error($"档案注册表不是合法 JSON：{ex.Message}，本次只读（原文件不动）");
            return new AccountRegistryState(root, SchemaVersion, [DefaultProfile(now)], "account-registry-unreadable");
        }

        if (document is null)
        {
            return new AccountRegistryState(root, SchemaVersion, [DefaultProfile(now)], "account-registry-unreadable");
        }

        if (document.Schema > SchemaVersion)
        {
            // 高版本注册表里可能有我们看不懂的档案：只读展示默认档案，绝不写回覆盖。
            log?.Warn($"档案注册表 schema={document.Schema} 比程序（{SchemaVersion}）新，只读");
            return new AccountRegistryState(
                root, document.Schema, [DefaultProfile(now)], $"account-registry-newer:{document.Schema}");
        }

        var profiles = (document.Profiles ?? [])
            .Where(p => p is not null && AccountProfileRules.AccountReason(p.AccountId) is null)
            .Select(p => Sanitize(p!))
            .ToList();

        // 默认档案恒存在：老用户升级上来时注册表里没有它，也要能列出「默认档案」并继续用原目录。
        if (!profiles.Any(p => p.IsDefault))
        {
            profiles.Insert(0, DefaultProfile(now));
        }

        return new AccountRegistryState(root, document.Schema <= 0 ? SchemaVersion : document.Schema, profiles, null);
    }

    /// <summary>原子写。失败抛 <c>account-registry-write-failed</c>（含磁盘/权限原因）。</summary>
    public static void Save(AccountRegistryState state, AgentLog? log = null)
    {
        if (state.ReadOnly)
        {
            throw new AccountRegistryException("account-registry-read-only", $"注册表只读（{state.ReadOnlyReason}），拒绝写回");
        }

        var path = PathFor(state.Root);
        var document = new FileDocument
        {
            Schema = SchemaVersion,
            Profiles = state.Profiles.Select(p => (ProfileEntry?)ToEntry(p)).ToList(),
        };

        Directory.CreateDirectory(state.Root);
        var temp = path + "." + Environment.ProcessId + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(document, Format));
            File.Move(temp, path, overwrite: true);
            log?.Info($"档案注册表已保存：{state.Profiles.Count} 个档案");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(temp, log);
            throw new AccountRegistryException("account-registry-write-failed", $"写注册表失败：{ex.Message}", ex);
        }
    }

    /// <summary>
    /// 新建档案：生成随机 ID、校验标签与服区、落盘。返回新档案。
    /// 失败抛 <c>label-*</c> / <c>region-invalid</c> / <c>account-registry-write-failed</c>。
    /// </summary>
    public static AccountProfile Create(
        AccountRegistryState state, string? label, string? regionId = null, AgentLog? log = null)
    {
        var labelReason = AccountProfileRules.LabelReason(label);
        if (labelReason is not null)
        {
            throw new AccountRegistryException(labelReason, $"档案标签不合法：{label}");
        }

        var region = string.IsNullOrWhiteSpace(regionId) ? DefaultRegionId : regionId;
        var regionReason = AccountProfileRules.RegionReason(region);
        if (regionReason is not null)
        {
            throw new AccountRegistryException(regionReason, $"服区不合法：{regionId}");
        }

        var now = DateTimeOffset.UtcNow;
        string id;
        do
        {
            id = AccountPaths.NewAccountId();
        }
        while (state.Find(id) is not null);

        var profile = new AccountProfile(
            id, label!.Trim(), region.ToLowerInvariant(), null, 0, now, now);
        Save(state.With(profile), log);
        return profile;
    }

    /// <summary>改标签（非法标签抛 <c>label-*</c>；档案不存在抛 <c>account-missing:&lt;id&gt;</c>）。</summary>
    public static AccountProfile Rename(
        AccountRegistryState state, string accountId, string? label, AgentLog? log = null)
    {
        var labelReason = AccountProfileRules.LabelReason(label);
        if (labelReason is not null)
        {
            throw new AccountRegistryException(labelReason, $"档案标签不合法：{label}");
        }

        var updated = state.Require(accountId).WithLabel(label!.Trim(), DateTimeOffset.UtcNow);
        Save(state.With(updated), log);
        return updated;
    }

    /// <summary>改服区：代次 +1（旧代次回包作废），业务数据改走另一份库。</summary>
    public static AccountProfile SetRegion(
        AccountRegistryState state, string accountId, string? regionId, AgentLog? log = null)
    {
        var regionReason = AccountProfileRules.RegionReason(regionId);
        if (regionReason is not null)
        {
            throw new AccountRegistryException(regionReason, $"服区不合法：{regionId}");
        }

        var updated = state.Require(accountId)
            .WithRegion(regionId!.Trim().ToLowerInvariant(), DateTimeOffset.UtcNow);
        Save(state.With(updated), log);
        return updated;
    }

    /// <summary>记录/清除窗口绑定。<paramref name="binding"/> 为 null 表示解绑（进程退出、重新登录等）。</summary>
    public static AccountProfile SetBinding(
        AccountRegistryState state, string accountId, BoundWindow? binding, AgentLog? log = null)
    {
        var updated = state.Require(accountId) with { Binding = binding, UpdatedAt = DateTimeOffset.UtcNow };
        Save(state.With(updated), log);
        return updated;
    }

    private static AccountProfile DefaultProfile(DateTimeOffset now)
        => new(AccountPaths.DefaultAccountId, "默认档案", DefaultRegionId, null, 0, now, now);

    /// <summary>把可疑输入收拾成「能安全显示」的样子：标签空就用档案 ID 兜底，服区非法就回落默认。</summary>
    private static AccountProfile Sanitize(ProfileEntry entry)
    {
        var accountId = entry.AccountId.Trim();
        var label = AccountProfileRules.LabelReason(entry.Label) is null ? entry.Label!.Trim() : accountId;
        var region = AccountProfileRules.RegionReason(entry.RegionId) is null
            ? entry.RegionId!.Trim().ToLowerInvariant()
            : DefaultRegionId;
        return new AccountProfile(
            accountId,
            label,
            region,
            entry.Binding,
            entry.Generation,
            entry.CreatedAt,
            entry.UpdatedAt);
    }

    private static ProfileEntry ToEntry(AccountProfile profile) => new()
    {
        AccountId = profile.AccountId,
        Label = profile.Label,
        RegionId = profile.RegionId,
        Binding = profile.Binding,
        Generation = profile.Generation,
        CreatedAt = profile.CreatedAt,
        UpdatedAt = profile.UpdatedAt,
    };

    private static void TryDelete(string path, AgentLog? log)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 临时文件删不掉不影响结论（真正的失败原因已经抛出），但要留痕，别让它变成无声垃圾。
            log?.Warn($"档案注册表临时文件清理失败（{Path.GetFileName(path)}）：{ex.Message}");
        }
    }

    /// <summary>磁盘格式。字段名走 camelCase，与手工查看/迁移脚本看到的一致。</summary>
    private sealed class FileDocument
    {
        public int Schema { get; set; }

        public List<ProfileEntry?>? Profiles { get; set; }
    }

    private sealed class ProfileEntry
    {
        public string AccountId { get; set; } = string.Empty;

        public string? Label { get; set; }

        public string? RegionId { get; set; }

        public BoundWindow? Binding { get; set; }

        public long Generation { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        public DateTimeOffset UpdatedAt { get; set; }
    }
}
