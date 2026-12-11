using System.Globalization;
using Microsoft.Data.Sqlite;
using XingYuan.Core.Hosting;
using XingYuan.Core.Logging;

namespace XingYuan.Core.Storage;

/// <summary>
/// 一次迁移的请求。源与目标都写全作用域：跨服区、跨档案的搬移是同一套代码，
/// 不允许调用方「只给个路径」绕开作用域校验。
/// </summary>
public sealed class BusinessMigrationRequest
{
    public required AccountScope Source { get; init; }

    public required string SourceKind { get; init; }

    public required AccountScope Target { get; init; }

    public required string TargetKind { get; init; }

    /// <summary>抢目标库门闩的窗口；默认 5 秒。</summary>
    public TimeSpan LatchTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>快照校验（行数/不变量）。返回 <c>null</c> 通过。</summary>
    public ISnapshotValidator? Validator { get; init; }

    /// <summary>
    /// 版本对齐：在替换完成后、事务内调用。返回 <c>null</c> 表示成功，返回字符串即失败原因（会变成
    /// <c>migration-post-verify-failed:&lt;原因&gt;</c> 并回滚）。
    /// <para>禁止在委托里再调 <see cref="BusinessStore.BeginWrite"/>（会自锁），用传进来的写句柄改表。</para>
    /// </summary>
    public Func<BusinessStore, BusinessWrite, string?>? Upgrade { get; init; }

    public AgentLog? Log { get; init; }
}

/// <summary>迁移报告。字段全部落地成日志一行，事后排障不靠猜。</summary>
public sealed record BusinessMigrationReport(
    string Reason,
    bool Succeeded,
    string? TargetPath,
    string? SourceHash,
    long RowsCopied,
    string? BackupPath,
    bool Frozen)
{
    internal static BusinessMigrationReport Failed(
        string reason, string? targetPath = null, string? sourceHash = null, string? backup = null, bool frozen = false)
        => new(reason, false, targetPath, sourceHash, 0, backup, frozen);
}

/// <summary>
/// 业务库迁移。顺序固定，不做「看情况跳一步」的优化——每一步都在挡一种已发生过的坏结果：
/// 门闩（迁移中有人写）→ 源快照（搬一半）→ 校验（搬的是坏的）→ 目标脏检查（覆盖掉已有业务数据）→
/// 原子替换 + 备份（换坏了回不去）→ 换后重开校验（换过去打不开或版本对不上）。
/// </summary>
public static class BusinessStoreMigrator
{
    private const string TimestampFormat = "yyyyMMddHHmmssfff";

    public static BusinessMigrationReport Migrate(BusinessMigrationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var log = request.Log;

        // 1. 作用域与库种类先校验：路径契约的错不能拖到写文件时才发现。
        string sourcePath;
        string targetPath;
        try
        {
            if (!BusinessStoreKinds.IsKnown(request.SourceKind))
                return Logged(log, BusinessMigrationReport.Failed($"business-kind-unknown:{request.SourceKind}"));
            if (!BusinessStoreKinds.IsKnown(request.TargetKind))
                return Logged(log, BusinessMigrationReport.Failed($"business-kind-unknown:{request.TargetKind}"));
            sourcePath = AccountPaths.DatabasePath(request.Source, request.SourceKind);
            targetPath = AccountPaths.DatabasePath(request.Target, request.TargetKind);
        }
        catch (AccountScopeException ex)
        {
            return Logged(log, BusinessMigrationReport.Failed(ex.Reason));
        }

        // 2. 抢目标库门闩：抢不到就什么都不动，目标库字节不变。
        if (!BusinessStoreLatch.TryAcquire(targetPath, request.LatchTimeout, out var latch, out _, log) ||
            latch is null)
        {
            return Logged(log, BusinessMigrationReport.Failed("migration-latch-busy", targetPath));
        }

        using var latchScope = latch;
        var tempPath = TempPathFor(targetPath, request.TargetKind);
        string? sourceHash = null;
        string? backupPath = null;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);

            // 3. 源库必须存在：迁移不负责“凭空造一个库”。
            if (!File.Exists(sourcePath))
            {
                return Logged(log, BusinessMigrationReport.Failed("migration-source-missing", targetPath));
            }

            sourceHash = BusinessStoreHashing.Sha256(sourcePath);

            // 4. 源库一致快照到临时文件（目标目录内，保证后面 File.Replace 不跨卷）。
            var opened = BusinessStore.Open(request.Source, request.SourceKind, log);
            if (opened.Store is not { } sourceStore)
            {
                return Logged(log, BusinessMigrationReport.Failed(
                    $"migration-source-unavailable:{opened.Refusal}", targetPath, sourceHash));
            }

            using (sourceStore)
            {
                if (sourceStore.FrozenReason is not null)
                {
                    return Logged(log, BusinessMigrationReport.Failed(
                        "migration-source-frozen", targetPath, sourceHash));
                }

                var versionText = sourceStore.Meta("schema_version");
                var version = int.TryParse(versionText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : (int?)null;
                if (version is { } newer && newer > BusinessStore.SchemaVersion)
                {
                    return Logged(log, BusinessMigrationReport.Failed(
                        "migration-source-newer", targetPath, sourceHash));
                }

                try
                {
                    sourceStore.CreateSnapshot(tempPath, request.Validator);
                }
                catch (BusinessStoreException ex)
                {
                    var reason = MapSnapshotReason(ex.Reason);
                    DeleteQuietly(tempPath, log);
                    return Logged(log, BusinessMigrationReport.Failed(reason, targetPath, sourceHash));
                }
            }

            // 5. 目标库已经有过业务提交（或已被冻结）：不覆盖，两份库都留着等人工判断。
            if (File.Exists(targetPath) && IsTargetDirty(request, log))
            {
                BusinessStoreFrozen.Write(targetPath, "migration-target-dirty", backupPath, log);
                DeleteQuietly(tempPath, log);
                return Logged(log, new BusinessMigrationReport(
                    "migration-target-dirty", false, targetPath, sourceHash, 0, backupPath, true));
            }

            // 6. 原子替换，旧库留 pre-migration 备份。
            BusinessStoreFiles.DeleteSidecars(targetPath, log);
            var stamp = DateTime.Now.ToString(TimestampFormat, CultureInfo.InvariantCulture);
            backupPath = File.Exists(targetPath) ? targetPath + ".pre-migration-" + stamp : null;
            try
            {
                if (backupPath is not null) File.Replace(tempPath, targetPath, backupPath, ignoreMetadataErrors: true);
                else File.Move(tempPath, targetPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 跨卷、被占用、权限不足都落这里：不降级成「复制过去试试」。
                log?.Warn($"business store: 迁移替换失败（{targetPath}）：{ex.Message}");
                DeleteQuietly(tempPath, log);
                return Logged(log, BusinessMigrationReport.Failed(
                    "migration-replace-failed", targetPath, sourceHash, backupPath));
            }

            BusinessStoreFiles.DeleteSidecars(targetPath, log);

            // 7. 换过去之后重开 + 版本对齐，任何一步失败都回滚到 pre-migration。
            var failure = PostVerify(request, targetPath, log, out var rows);
            if (failure is not null)
            {
                var restored = RestoreFromBackup(targetPath, backupPath, log);
                BusinessStoreFrozen.Write(targetPath, $"migration-post-verify-failed:{failure}", backupPath, log);
                log?.Warn($"business store: 迁移写后校验失败（{failure}），回滚={(restored ? "ok" : "failed")}");
                return Logged(log, new BusinessMigrationReport(
                    $"migration-post-verify-failed:{failure}", false, targetPath, sourceHash, 0, backupPath, true));
            }

            return Logged(log, new BusinessMigrationReport(
                "migration-succeeded", true, targetPath, sourceHash, rows, backupPath, false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            log?.Warn($"business store: 迁移中断（{ex.GetType().Name}）：{ex.Message}");
            DeleteQuietly(tempPath, log);
            return Logged(log, BusinessMigrationReport.Failed("migration-io-failed", targetPath, sourceHash, backupPath));
        }
    }

    /// <summary>
    /// 一键回滚：把 <c>pre-migration</c> 备份放回原位并解除冻结标记（人工确认后调用）。
    /// </summary>
    public static BusinessMigrationReport Restore(
        AccountScope scope, string kind, string backupPath, TimeSpan? latchTimeout = null, AgentLog? log = null)
    {
        string targetPath;
        try
        {
            if (!BusinessStoreKinds.IsKnown(kind)) return BusinessMigrationReport.Failed($"business-kind-unknown:{kind}");
            targetPath = AccountPaths.DatabasePath(scope, kind);
        }
        catch (AccountScopeException ex)
        {
            return BusinessMigrationReport.Failed(ex.Reason);
        }

        if (!File.Exists(backupPath))
        {
            return Logged(log, BusinessMigrationReport.Failed("migration-backup-missing", targetPath));
        }

        var wait = latchTimeout ?? TimeSpan.FromSeconds(5);
        if (!BusinessStoreLatch.TryAcquire(targetPath, wait, out var latch, out _, log) || latch is null)
        {
            return Logged(log, BusinessMigrationReport.Failed("migration-latch-busy", targetPath));
        }

        using var latchScope = latch;
        if (!RestoreFromBackup(targetPath, backupPath, log))
        {
            return Logged(log, BusinessMigrationReport.Failed("migration-restore-failed", targetPath, backup: backupPath));
        }

        BusinessStoreFrozen.Delete(targetPath);
        log?.Info($"business store: 已从备份回滚 {targetPath} <- {backupPath}");
        return Logged(log, new BusinessMigrationReport("migration-restored", true, targetPath, null, 0, backupPath, false));
    }

    /// <summary>写后校验：重开 → 版本对齐 → 行数 → 调用方校验器。返回 <c>null</c> 表示通过。</summary>
    private static string? PostVerify(
        BusinessMigrationRequest request, string targetPath, AgentLog? log, out long rows)
    {
        rows = 0;
        var opened = BusinessStore.Open(request.Target, request.TargetKind, log);
        if (opened.Store is not { } store) return "open:" + opened.Refusal;
        if (store.FrozenReason is not null) return "frozen:" + store.FrozenReason;

        using (store)
        {
            try
            {
                if (store.NeedsMigration)
                {
                    using var write = store.BeginWriteCore(allowSchemaWrite: true);
                    string? upgradeFailure;
                    if (request.Upgrade is { } upgrade)
                    {
                        upgradeFailure = upgrade(store, write);
                    }
                    else
                    {
                        // 没有模块级对齐需求：只把共享版本号抬到当前版本（v1 之前没有模块表，等价“无结构变化”）。
                        BusinessStoreSql.SetMeta(write.Connection, write.Transaction, "schema_version",
                            BusinessStore.SchemaVersion.ToString(CultureInfo.InvariantCulture));
                        BusinessStoreSql.SetMeta(write.Connection, write.Transaction, "migrated_at",
                            DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
                        upgradeFailure = null;
                    }

                    if (upgradeFailure is not null)
                    {
                        write.Rollback();
                        return upgradeFailure;
                    }

                    write.Commit();
                }

                rows = store.CountRows();
                return request.Validator?.Validate(targetPath);
            }
            catch (BusinessStoreException ex)
            {
                return ex.Reason;
            }
            catch (SqliteException ex)
            {
                return "sqlite:" + ex.SqliteErrorCode.ToString(CultureInfo.InvariantCulture);
            }
        }
    }

    /// <summary>目标库是否已经“用过”：有过业务提交、已被冻结、或根本打不开（打不开也不能覆盖）。</summary>
    private static bool IsTargetDirty(BusinessMigrationRequest request, AgentLog? log)
    {
        var opened = BusinessStore.Open(request.Target, request.TargetKind, log);
        if (opened.Store is not { } store)
        {
            log?.Warn($"business store: 目标库打不开（{opened.Refusal}），按“已脏”处理，不覆盖");
            return true;
        }

        using (store)
        {
            if (store.FrozenReason is not null) return true;
            return store.WriteCommits > 0;
        }
    }

    private static bool RestoreFromBackup(string targetPath, string? backupPath, AgentLog? log)
    {
        try
        {
            BusinessStoreFiles.DeleteSidecars(targetPath, log);
            if (backupPath is not null && File.Exists(backupPath))
            {
                File.Move(backupPath, targetPath, overwrite: true);
            }
            else
            {
                File.Delete(targetPath);
            }

            BusinessStoreFiles.DeleteSidecars(targetPath, log);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Warn($"business store: 回滚失败（{targetPath}）：{ex.Message}");
            return false;
        }
    }

    private static string TempPathFor(string targetPath, string kind)
        => Path.Combine(Path.GetDirectoryName(targetPath)!, kind + ".migrating.db");

    /// <summary>快照的失败原因换成迁移口径：<c>snapshot-*</c> → <c>migration-*</c>。</summary>
    private static string MapSnapshotReason(string reason)
    {
        if (reason == "snapshot-busy") return "migration-source-busy";
        if (reason.StartsWith("snapshot-verify-failed:", StringComparison.Ordinal))
        {
            return "migration-verify-failed:" + reason["snapshot-verify-failed:".Length..];
        }

        return reason.StartsWith("snapshot-", StringComparison.Ordinal)
            ? "migration-" + reason["snapshot-".Length..]
            : reason;
    }

    private static void DeleteQuietly(string path, AgentLog? log)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            BusinessStoreFiles.DeleteSidecars(path, log);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Warn($"business store: 临时文件删除失败（{path}）：{ex.Message}");
        }
    }

    private static BusinessMigrationReport Logged(AgentLog? log, BusinessMigrationReport report)
    {
        var line =
            $"business migrate: reason={report.Reason} ok={(report.Succeeded ? "yes" : "no")} " +
            $"target={report.TargetPath ?? "-"} rows={report.RowsCopied.ToString(CultureInfo.InvariantCulture)} " +
            $"backup={(report.BackupPath is null ? "-" : Path.GetFileName(report.BackupPath))} " +
            $"frozen={(report.Frozen ? "yes" : "no")} source-hash={report.SourceHash ?? "-"}";
        if (report.Succeeded) log?.Info(line);
        else log?.Warn(line);
        return report;
    }
}
