using XingYuan.Core.Hosting;

/// <summary>
/// p3-6 共用夹具：临时产品根、作用域换算、清理。
/// <para>
/// 所有用例都跑 <c>%TEMP%</c> 下的独立根，绝不用正式数据目录（不变式 21）：
/// <see cref="AccountPaths.UseProductRoot"/> 是全局开关，所以进出都必须成对恢复。
/// </para>
/// </summary>
internal static class AccountFixtures
{
    /// <summary>开一个全新的临时产品根（存在、为空）。</summary>
    internal static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "xy-account-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(root);
        return root;
    }

    /// <summary>把全局产品根指向 <paramref name="root"/> 跑一段用例；结束时无条件恢复。</summary>
    internal static void InRoot(string root, Action body)
    {
        AccountPaths.UseProductRoot(root);
        try
        {
            body();
        }
        finally
        {
            AccountPaths.UseProductRoot(null);
        }
    }

    /// <summary>在当前产品根下换作用域（调用方必须已在 <see cref="InRoot"/> 里）。</summary>
    internal static AccountScope Scope(string account, string region = AccountRegistry.DefaultRegionId)
        => AccountPaths.Create(account, region);

    /// <summary>默认作用域（默认档案 + 默认服区）。</summary>
    internal static AccountScope DefaultScope()
        => AccountPaths.Create(AccountPaths.DefaultAccountId, AccountRegistry.DefaultRegionId);

    /// <summary>删临时根。删不掉只提示，不当作用例失败（文件可能被句柄短暂占住）。</summary>
    internal static void Clean(string root)
    {
        try
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"  note 临时根清理未完成（{ex.GetType().Name}）：{root}");
        }
    }

    /// <summary>取一个动作的具名原因（注册表异常）；没抛返回 <c>null</c>。</summary>
    internal static string? RegistryReason(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (AccountRegistryException ex)
        {
            return ex.Reason;
        }
        catch (AccountScopeException ex)
        {
            return ex.Reason;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 不是具名原因也要显式暴露，不能被当成「校验通过」。
            return "unexpected:" + ex.GetType().Name;
        }
    }

    /// <summary>造一个窗口身份（句柄复用用例要能只改其中一项）。</summary>
    internal static BoundWindow Window(long handle = 4660, int processId = 4242, long ticks = 638_000_000_000_000_000)
        => new(handle, processId, ticks, "星原");
}
