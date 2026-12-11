using XingYuan.Core.Hosting;
using XingYuan.Core.Storage;

/// <summary>
/// p3-storage 三份用例文件共用的门禁小工具：取具名原因、打开即断言、标准迁移请求。
/// 放在这里是为了让每份用例文件只管自己的契约，不各写一套样板。
/// </summary>
internal static class BusinessStoreTestHelpers
{
    /// <summary>本套件统一用抽卡库当样品。</summary>
    internal const string Kind = BusinessStoreKinds.Gacha;

    /// <summary>跑一个动作并取它的具名原因；没抛异常返回 <c>null</c>。</summary>
    internal static string? ReasonOf(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (AccountScopeException ex)
        {
            return ex.Reason;
        }
        catch (BusinessStoreException ex)
        {
            return ex.Reason;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 不是具名原因也要给出可见的失败信号，不能让用例看起来“通过”。
            return "unexpected:" + ex.GetType().Name;
        }
    }

    /// <summary>打开成功才算能继续：失败时记一条 FAIL 并返回 null，让调用方直接退出该用例。</summary>
    internal static BusinessStore? TryOpen(
        Action<bool, string> check,
        AccountScope scope,
        string name,
        string kind = Kind,
        BusinessStoreMode mode = BusinessStoreMode.ReadWrite)
    {
        var opened = BusinessStore.Open(scope, kind, BusinessStoreFixtures.Log, mode);
        if (opened.Store is { } store)
        {
            check(true, name);
            return store;
        }

        check(false, $"{name}（被拒：{opened.Refusal ?? "无原因"}）");
        return null;
    }

    /// <summary>标准迁移请求：门闩窗口压到 500ms，否则失败用例会把 5 秒白等进套件耗时。</summary>
    internal static BusinessMigrationRequest Request(
        AccountScope source, AccountScope target, string? targetKind = null, string sourceKind = Kind)
        => new()
        {
            Source = source,
            SourceKind = sourceKind,
            Target = target,
            TargetKind = targetKind ?? sourceKind,
            LatchTimeout = TimeSpan.FromMilliseconds(500),
            Log = BusinessStoreFixtures.Log,
        };

    /// <summary>迁移用的临时件路径（与组件内部的 <c>&lt;kind&gt;.migrating.db</c> 口径一致）。</summary>
    internal static string TempPathOf(string targetPath, string kind = Kind)
        => Path.Combine(Path.GetDirectoryName(targetPath)!, kind + ".migrating.db");

    /// <summary>对一个库文件执行一条 SQL（开、执行、关；绝不留句柄挡住后面的文件操作）。</summary>
    internal static void ExecOnFile(string databasePath, string sql)
    {
        using var db = BusinessStoreFixtures.OpenBare(databasePath);
        BusinessStoreFixtures.Exec(db, sql);
    }

    /// <summary>固定返回失败原因的校验器：用例只需要「校验不通过」这一种行为。</summary>
    internal sealed class RejectingValidator(string reason) : ISnapshotValidator
    {
        public string? Validate(string snapshotPath) => reason;
    }
}
