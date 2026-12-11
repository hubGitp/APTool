using System.Text.Json.Nodes;

namespace XingYuan.Core.Hosting;

/// <summary>
/// 一次会话的身份：档案 + 服区 + 代次。
/// <para>
/// Worker 与 App 各持一份，App 每次发命令都带上自己的身份，Worker 逐字段核对：
/// 不符就回 <c>session-mismatch:&lt;字段&gt;</c> 并且**不执行**。这是「两台后端同时活着」的最后一道闸——
/// 管道名不同已经挡了大部分，但代码路径里出现「把命令发给刚退出的旧 Worker」时只有身份能兜住。
/// </para>
/// <para>
/// 缺字段的老客户端按默认档案处理：老版本只可能连着默认档案的 Worker，这个降级不会让隔离失效。
/// </para>
/// </summary>
public readonly record struct SessionIdentity(AccountScope Scope, long Generation)
{
    /// <summary>默认身份：默认档案 + 默认服区 + 代次 0（老客户端缺省就是这个）。</summary>
    public static SessionIdentity Default => new(
        new AccountScope(AccountPaths.DefaultAccountId, AccountRegistry.DefaultRegionId), 0);

    /// <summary>档案 ID。</summary>
    public string AccountId => Scope.AccountId;

    /// <summary>服区 ID。</summary>
    public string RegionId => Scope.RegionId;

    /// <summary>是不是默认档案（默认档案吃老行为：老客户端、老路径、老凭据）。</summary>
    public bool IsDefault
        => string.Equals(Scope.AccountId, AccountPaths.DefaultAccountId, StringComparison.Ordinal)
           && string.Equals(Scope.RegionId, AccountRegistry.DefaultRegionId, StringComparison.Ordinal)
           && Generation == 0;

    /// <summary>换代次（同一个档案的下一次运行）。</summary>
    public SessionIdentity WithGeneration(long generation) => new(Scope, generation);

    /// <summary>
    /// 解析命令行/界面传来的三件套。缺省＝默认档案。
    /// 失败原因：<c>session-account-invalid</c> / <c>session-region-invalid</c> / <c>session-generation-invalid</c>。
    /// </summary>
    public static bool TryParse(
        string? accountId, string? regionId, string? generation,
        out SessionIdentity identity, out string? reason)
    {
        identity = Default;
        AccountScope scope;
        try
        {
            scope = AccountPaths.Create(
                string.IsNullOrWhiteSpace(accountId) ? AccountPaths.DefaultAccountId : accountId.Trim(),
                string.IsNullOrWhiteSpace(regionId) ? AccountRegistry.DefaultRegionId : regionId.Trim());
        }
        catch (AccountScopeException ex)
        {
            reason = string.Equals(ex.Reason, "account-invalid", StringComparison.Ordinal)
                ? "session-account-invalid"
                : "session-region-invalid";
            return false;
        }

        var generationValue = 0L;
        if (!string.IsNullOrWhiteSpace(generation)
            && !long.TryParse(generation.Trim(), out generationValue))
        {
            reason = "session-generation-invalid";
            return false;
        }

        if (generationValue < 0)
        {
            reason = "session-generation-invalid";
            return false;
        }

        identity = new SessionIdentity(scope, generationValue);
        reason = null;
        return true;
    }

    /// <summary>本身份要随消息发出去的三件套（camelCase 键，与协议一致）。</summary>
    public JsonObject ToJson() => new()
    {
        ["account"] = Scope.AccountId,
        ["region"] = Scope.RegionId,
        ["generation"] = Generation,
    };

    /// <summary>
    /// 核对一条命令携带的身份。<c>null</c> 表示放行；否则返回具名原因
    /// （<c>session-mismatch:account</c> / <c>:region</c> / <c>:generation</c> / <c>:missing</c>）。
    /// </summary>
    public string? Validate(JsonNode? args)
    {
        var accountNode = args?["account"];
        var regionNode = args?["region"];
        var generationNode = args?["generation"];
        var hasAny = accountNode is not null || regionNode is not null || generationNode is not null;

        if (!hasAny)
        {
            // 老客户端一个字段都没有：只有在默认档案上才成立。
            return IsDefault ? null : "session-mismatch:missing";
        }

        var account = ReadText(accountNode);
        var region = ReadText(regionNode);
        var generation = ReadText(generationNode);

        var effectiveAccount = string.IsNullOrWhiteSpace(account) ? AccountPaths.DefaultAccountId : account.Trim();
        if (!string.Equals(effectiveAccount, Scope.AccountId, StringComparison.Ordinal))
        {
            return "session-mismatch:account";
        }

        var effectiveRegion = string.IsNullOrWhiteSpace(region)
            ? AccountRegistry.DefaultRegionId
            : region.Trim().ToLowerInvariant();
        if (!string.Equals(effectiveRegion, Scope.RegionId, StringComparison.Ordinal))
        {
            return "session-mismatch:region";
        }

        if (!string.IsNullOrWhiteSpace(generation)
            && (!long.TryParse(generation.Trim(), out var value) || value != Generation))
        {
            return "session-mismatch:generation";
        }

        return null;
    }

    public override string ToString() => $"{Scope.AccountId}/{Scope.RegionId}#{Generation}";

    /// <summary>把 JSON 值读成字符串：数字与字符串两种写法都收（测试与脚本各有习惯）。</summary>
    private static string? ReadText(JsonNode? node)
    {
        if (node is null) return null;
        try
        {
            return node.GetValueKind() switch
            {
                System.Text.Json.JsonValueKind.String => node.GetValue<string>(),
                System.Text.Json.JsonValueKind.Number => node.ToJsonString(),
                _ => null,
            };
        }
        catch (InvalidOperationException)
        {
            // 值为对象/数组：本字段只可能是标量，读不出来按“没给”处理（后续比较会判不匹配）
            return null;
        }
    }
}
