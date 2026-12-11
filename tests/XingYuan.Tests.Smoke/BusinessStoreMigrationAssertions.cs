using System.Globalization;
using XingYuan.Core.Hosting;
using XingYuan.Core.Storage;

/// <summary>
/// p3-storage 用例 8~11：迁移成功与三条失败路径（校验失败、目标已脏、写后修复失败）。
/// <para>
/// 三条失败路径的共同要求是「源库一个字节都不变」：所以每条都先记源库 SHA-256 再比。
/// </para>
/// </summary>
internal static class BusinessStoreMigrationAssertions
{
    internal static void Run(Action<bool, string> check)
    {
        MigrationSucceeds(check);
        MigrationVerifyFails(check);
        MigrationTargetDirty(check);
        MigrationPostVerifyRollsBack(check);
    }

    /// <summary>⑧迁移成功：行数一致、有 pre-migration 备份、能一键回滚复现。</summary>
    private static void MigrationSucceeds(Action<bool, string> check)
    {
        var source = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "move1");
        BusinessStoreFixtures.CreateSeed(
            BusinessStoreFixtures.PathOf(source, BusinessStoreTestHelpers.Kind), rows: 6);

        var target = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "move2");
        var targetPath = BusinessStoreFixtures.PathOf(target, BusinessStoreTestHelpers.Kind);

        var first = BusinessStoreMigrator.Migrate(BusinessStoreTestHelpers.Request(source, target));
        check(first.Succeeded && first.Reason == "migration-succeeded", $"8) 首次迁移成功（{first.Reason}）");
        check(first.BackupPath is null, "8) 目标原本不存在，所以没有 pre-migration 备份");
        check(BusinessStoreFixtures.CountRowsOf(targetPath) == 6, "8) 迁移后目标库行数一致");
        check(BusinessStoreFixtures.ReadMeta(targetPath, "schema_version") == "1", "8) 迁移后目标库版本为 1");
        check(first.SourceHash == BusinessStoreFixtures.Sha(BusinessStoreFixtures.PathOf(source, BusinessStoreTestHelpers.Kind)), "8) 报告里的源哈希就是源库的哈希");
        var firstHash = BusinessStoreFixtures.Sha(targetPath);

        var second = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "move3");
        BusinessStoreFixtures.CreateSeed(
            BusinessStoreFixtures.PathOf(second, BusinessStoreTestHelpers.Kind), rows: 7);
        var again = BusinessStoreMigrator.Migrate(BusinessStoreTestHelpers.Request(second, target));
        check(again.Succeeded && again.Reason == "migration-succeeded", $"8) 第二次迁移成功（{again.Reason}）");
        check(again.BackupPath is not null && File.Exists(again.BackupPath), "8) 目标已存在时留下 pre-migration 备份");
        check(
            again.BackupPath is not null && BusinessStoreFixtures.Sha(again.BackupPath) == firstHash,
            "8) 备份就是迁移前的那份库（哈希相等）");
        check(BusinessStoreFixtures.CountRowsOf(targetPath) == 7, "8) 迁移后行数按新源更新");
        check(again.RowsCopied > 0, $"8) 报告里带搬运行数（{again.RowsCopied.ToString(CultureInfo.InvariantCulture)}）");

        var backup = again.BackupPath!;
        var restored = BusinessStoreMigrator.Restore(
            target, BusinessStoreTestHelpers.Kind, backup, TimeSpan.FromMilliseconds(500), BusinessStoreFixtures.Log);
        check(restored.Succeeded && restored.Reason == "migration-restored", $"8) Restore 一键回滚成功（{restored.Reason}）");
        check(BusinessStoreFixtures.Sha(targetPath) == firstHash, "8) 回滚后目标库与备份逐字节相等");
        check(BusinessStoreFixtures.CountRowsOf(targetPath) == 6, "8) 回滚后行数回到迁移前");
        check(!File.Exists(backup), "8) 回滚把备份放回原位，不再留第二份");
    }

    /// <summary>⑨迁移校验失败：源库不动、无半成品、目标库不出现。</summary>
    private static void MigrationVerifyFails(Action<bool, string> check)
    {
        var source = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "ver1");
        var sourcePath = BusinessStoreFixtures.PathOf(source, BusinessStoreTestHelpers.Kind);
        BusinessStoreFixtures.CreateSeed(sourcePath, rows: 4);
        var sourceHash = BusinessStoreFixtures.Sha(sourcePath);

        var target = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "ver2");
        var targetPath = BusinessStoreFixtures.PathOf(target, BusinessStoreTestHelpers.Kind);
        var temp = BusinessStoreTestHelpers.TempPathOf(targetPath);

        var report = BusinessStoreMigrator.Migrate(new BusinessMigrationRequest
        {
            Source = source,
            SourceKind = BusinessStoreTestHelpers.Kind,
            Target = target,
            TargetKind = BusinessStoreTestHelpers.Kind,
            LatchTimeout = TimeSpan.FromMilliseconds(500),
            Validator = new BusinessStoreTestHelpers.RejectingValidator("rows-mismatch"),
            Log = BusinessStoreFixtures.Log,
        });

        check(
            report.Reason == "migration-verify-failed:rows-mismatch",
            $"9) 校验器不通过时给出具名原因（实际 {report.Reason}）");
        check(!report.Succeeded, "9) 校验失败不算成功");
        check(BusinessStoreFixtures.Sha(sourcePath) == sourceHash, "9) 校验失败时源库哈希不变");
        check(!File.Exists(targetPath), "9) 校验失败不产生目标库");
        check(!File.Exists(temp), "9) 校验失败不留临时件");

        var missingKind = BusinessStoreMigrator.Migrate(
            BusinessStoreTestHelpers.Request(
                source, BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "ver3"), "gactha"));
        check(
            missingKind.Reason == "business-kind-unknown:gactha",
            $"9) 未知库种类直接拒（实际 {missingKind.Reason}）");

        var noSource = BusinessStoreMigrator.Migrate(
            BusinessStoreTestHelpers.Request(
                BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "ver4"), target));
        check(
            noSource.Reason == "migration-source-missing",
            $"9) 源库不存在时报 migration-source-missing（实际 {noSource.Reason}）");
    }

    /// <summary>⑩目标库已脏：拒绝覆盖，两份库都保留，并写冻结标记。</summary>
    private static void MigrationTargetDirty(Action<bool, string> check)
    {
        var source = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "dirty1");
        var sourcePath = BusinessStoreFixtures.PathOf(source, BusinessStoreTestHelpers.Kind);
        BusinessStoreFixtures.CreateSeed(sourcePath, rows: 3);

        var target = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "dirty2");
        var targetPath = BusinessStoreFixtures.PathOf(target, BusinessStoreTestHelpers.Kind);
        BusinessStoreFixtures.CreateSeed(targetPath, rows: 2);

        var targetStore = BusinessStoreTestHelpers.TryOpen(check, target, "10) 目标库用例打开目标库");
        if (targetStore is null) return;
        using (targetStore)
        {
            using var write = targetStore.BeginWrite();
            BusinessStoreFixtures.Exec(
                write.Connection, $"INSERT INTO {BusinessStoreFixtures.RollTable}(id,item) VALUES(50,'target-data');");
            _ = write.Transaction;
            write.Commit();
        }

        var sourceHash = BusinessStoreFixtures.Sha(sourcePath);
        var targetHash = BusinessStoreFixtures.Sha(targetPath);

        var report = BusinessStoreMigrator.Migrate(BusinessStoreTestHelpers.Request(source, target));
        check(report.Reason == "migration-target-dirty", $"10) 目标库有业务提交时拒绝覆盖（实际 {report.Reason}）");
        check(report.Frozen, "10) 报告标记为已冻结");
        check(File.Exists(BusinessStoreFrozen.PathFor(targetPath)), "10) 冻结标记已落盘");
        check(File.Exists(sourcePath) && File.Exists(targetPath), "10) 两份库都保留下来等人工判断");
        check(BusinessStoreFixtures.Sha(targetPath) == targetHash, "10) 目标库字节不变");
        check(BusinessStoreFixtures.Sha(sourcePath) == sourceHash, "10) 源库字节不变");
        check(BusinessStoreFixtures.ReadMeta(targetPath, "write_commits") == "1", "10) 目标库原有的业务提交还在");
        check(BusinessStoreFixtures.ReadMeta(sourcePath, "write_commits") is null, "10) 源库没有被顺带改写");
        check(BusinessStoreFrozen.Delete(targetPath), "10) 人工确认后可解除冻结标记");
    }

    /// <summary>⑪写后修复失败：回滚到 pre-migration，写冻结标记，库转为只读。</summary>
    private static void MigrationPostVerifyRollsBack(Action<bool, string> check)
    {
        var source = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "boom1");
        BusinessStoreFixtures.CreateSeed(
            BusinessStoreFixtures.PathOf(source, BusinessStoreTestHelpers.Kind), rows: 3, schemaVersion: 0);

        var target = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "boom2");
        var targetPath = BusinessStoreFixtures.PathOf(target, BusinessStoreTestHelpers.Kind);
        BusinessStoreFixtures.CreateSeed(targetPath, rows: 2);
        var targetHash = BusinessStoreFixtures.Sha(targetPath);

        var report = BusinessStoreMigrator.Migrate(new BusinessMigrationRequest
        {
            Source = source,
            SourceKind = BusinessStoreTestHelpers.Kind,
            Target = target,
            TargetKind = BusinessStoreTestHelpers.Kind,
            LatchTimeout = TimeSpan.FromMilliseconds(500),
            Upgrade = (_, _) => "repair-boom",
            Log = BusinessStoreFixtures.Log,
        });

        check(
            report.Reason == "migration-post-verify-failed:repair-boom",
            $"11) 写后修复失败给出具名原因（实际 {report.Reason}）");
        check(report.Frozen, "11) 写后修复失败时判定为冻结");
        check(BusinessStoreFixtures.Sha(targetPath) == targetHash, "11) 已回滚到迁移前的那份库（哈希相等）");
        check(!File.Exists(BusinessStoreTestHelpers.TempPathOf(targetPath)), "11) 回滚后不留临时件");

        var opened = BusinessStore.Open(target, BusinessStoreTestHelpers.Kind, BusinessStoreFixtures.Log);
        if (opened.Store is not { } store)
        {
            check(false, $"11) 冻结库仍能只读打开（被拒：{opened.Refusal ?? "无原因"}）");
            return;
        }

        using (store)
        {
            check(opened.ReadOnly, "11) 冻结库打开后是只读");
            check(
                opened.Degraded == "business-frozen:migration-post-verify-failed:repair-boom",
                $"11) 降级原因带冻结来源（实际 {opened.Degraded ?? "空"}）");
            check(
                BusinessStoreTestHelpers.ReasonOf(() => { using var write = store.BeginWrite(); })
                == "business-frozen:migration-post-verify-failed:repair-boom",
                "11) 冻结库写入被具名拒绝");
        }
    }
}
