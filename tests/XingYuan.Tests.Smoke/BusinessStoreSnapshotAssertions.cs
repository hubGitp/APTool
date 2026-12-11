using XingYuan.Core.Hosting;
using XingYuan.Core.Storage;

/// <summary>
/// p3-storage 用例 5~7：一致快照（WAL 归位）、外部写锁、独占门闩。
/// <para>
/// 这里全部用裸连接造“外敌占位”：<see cref="BusinessStore"/> 自己带进程内门闩，
/// 用它来抢自己会变成自锁，测不出跨进程的真实行为。
/// </para>
/// </summary>
internal static class BusinessStoreSnapshotAssertions
{
    internal static void Run(Action<bool, string> check)
    {
        SnapshotIncludesLatestCommit(check);
        SnapshotBusy(check);
        LatchBusy(check);
    }

    /// <summary>⑤WAL 一致快照：还没归位的已提交事务必须出现在快照里。</summary>
    private static void SnapshotIncludesLatestCommit(Action<bool, string> check)
    {
        var scope = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "snap");
        var path = BusinessStoreFixtures.PathOf(scope, BusinessStoreTestHelpers.Kind);
        BusinessStoreFixtures.CreateSeed(path, rows: 2);
        var store = BusinessStoreTestHelpers.TryOpen(check, scope, "5) 快照用例打开源库");
        if (store is null) return;

        using (store)
        {
            using (var write = store.BeginWrite())
            {
                BusinessStoreFixtures.Exec(
                    write.Connection, $"INSERT INTO {BusinessStoreFixtures.RollTable}(id,item) VALUES(3,'fresh');");
                _ = write.Transaction;
                write.Commit();
            }

            var wal = path + "-wal";
            check(
                File.Exists(wal) && new FileInfo(wal).Length > 0,
                "5) 提交后 WAL 里还有未归位的帧（用例前提成立）");

            var destination = Path.Combine(BusinessStoreFixtures.Root, "snapshots", "snap-gacha.db");
            var snapshot = store.CreateSnapshot(destination);
            check(File.Exists(snapshot.Path) && snapshot.Bytes > 0, "5) 快照文件已生成且非空");
            // 立刻查：快照必须是自包含的单文件，旁挂 -wal 一律不许带出来（后续断言会开只读连接，先查干净）。
            check(!File.Exists(destination + "-wal"), "5) 快照副本旁不残留 -wal");
            check(snapshot.Sha256 == BusinessStoreFixtures.Sha(destination), "5) 快照报告里带正确的 SHA-256");
            check(BusinessStoreFixtures.CountRowsOf(destination) == 3, "5) 快照包含最近一次已提交事务（3 行）");
            check(
                BusinessStoreFixtures.ScalarLongOn(
                    destination, $"SELECT count(*) FROM {BusinessStoreFixtures.RollTable} WHERE item='fresh';") == 1,
                "5) 快照逐条比对：新行的内容一致");
        }
    }

    /// <summary>⑥快照/迁移遇到外部写锁：具名拒绝，源库不动，不留半截副本。</summary>
    private static void SnapshotBusy(Action<bool, string> check)
    {
        var scope = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "busy");
        var path = BusinessStoreFixtures.PathOf(scope, BusinessStoreTestHelpers.Kind);
        BusinessStoreFixtures.CreateSeed(path, rows: 3);
        var store = BusinessStoreTestHelpers.TryOpen(check, scope, "6) 繁忙用例打开源库");
        if (store is null) return;

        var hashBefore = BusinessStoreFixtures.Sha(path);
        using (store)
        {
            var destination = Path.Combine(BusinessStoreFixtures.Root, "snapshots", "busy.db");
            using (BusinessStoreFixtures.HoldWriteTransaction(path))
            {
                var reason = BusinessStoreTestHelpers.ReasonOf(() => store.CreateSnapshot(destination));
                check(
                    reason == "snapshot-busy",
                    $"6) 外部持写事务时快照报 snapshot-busy（实际 {reason ?? "没报错"}）");
            }

            check(!File.Exists(destination), "6) 快照失败不留下半截副本");
        }

        check(BusinessStoreFixtures.Sha(path) == hashBefore, "6) 快照被拒时源库哈希不变");

        // 同一场景走迁移口径：snapshot-busy 要翻成 migration-source-busy，且目标库不该出现。
        var target = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "busy-target");
        var targetPath = BusinessStoreFixtures.PathOf(target, BusinessStoreTestHelpers.Kind);
        BusinessMigrationReport report;
        using (BusinessStoreFixtures.HoldWriteTransaction(path))
        {
            report = BusinessStoreMigrator.Migrate(BusinessStoreTestHelpers.Request(scope, target));
        }

        check(
            report.Reason == "migration-source-busy",
            $"6) 迁移遇到外部写锁报 migration-source-busy（实际 {report.Reason}）");
        check(BusinessStoreFixtures.Sha(path) == hashBefore, "6) 迁移被拒时源库哈希不变");
        check(!File.Exists(targetPath), "6) 迁移被拒时目标库不存在");
    }

    /// <summary>⑦门闩：外部占住 .latch 时迁移一步都不做。</summary>
    private static void LatchBusy(Action<bool, string> check)
    {
        var source = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "latch1");
        BusinessStoreFixtures.CreateSeed(BusinessStoreFixtures.PathOf(source, BusinessStoreTestHelpers.Kind), rows: 2);

        var target = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "latch2");
        var targetPath = BusinessStoreFixtures.PathOf(target, BusinessStoreTestHelpers.Kind);
        BusinessStoreFixtures.CreateSeed(targetPath, rows: 1);
        var targetHash = BusinessStoreFixtures.Sha(targetPath);
        var temp = BusinessStoreTestHelpers.TempPathOf(targetPath);

        BusinessMigrationReport report;
        using (new FileStream(
                   BusinessStoreLatch.PathFor(targetPath), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            report = BusinessStoreMigrator.Migrate(BusinessStoreTestHelpers.Request(source, target));
        }

        check(
            report.Reason == "migration-latch-busy",
            $"7) 门闩被占报 migration-latch-busy（实际 {report.Reason}）");
        check(BusinessStoreFixtures.Sha(targetPath) == targetHash, "7) 门闩被占时目标库字节不变");
        check(!File.Exists(temp), "7) 门闩被占时没有临时件");
    }
}
