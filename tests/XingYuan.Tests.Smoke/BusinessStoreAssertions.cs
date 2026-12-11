using System.Globalization;
using System.Text;
using XingYuan.Core.Hosting;
using XingYuan.Core.Storage;

/// <summary>
/// <c>--suite=p3-storage</c>：业务库共享组件的门禁（总纲 §三 测试档 + §四 13 条评审落地）。
/// <para>
/// 12 组用例拆成三份文件：本文件管路径/版本门禁/损坏（1~4、12），
/// 快照与门闩在 <see cref="BusinessStoreSnapshotAssertions"/>，迁移四组在
/// <see cref="BusinessStoreMigrationAssertions"/>。每组自带作用域（不同服区），互不共享库文件，
/// 失败时能直接从用例名定位到「哪条契约破了」。
/// </para>
/// </summary>
internal static class BusinessStoreAssertions
{
    internal static void Run(Action<bool, string> check)
    {
        // ①-A 默认档案的路径契约要在换产品根之前算：换完以后 Official 就指向临时目录了。
        var defaultScope = AccountPaths.Create(AccountPaths.DefaultAccountId, "asia");
        check(
            string.Equals(AccountPaths.Root(defaultScope), DataDirectory.Official, StringComparison.OrdinalIgnoreCase),
            "1) 默认档案仍映射到原数据目录（升级不搬库）");
        check(
            string.Equals(
                AccountPaths.BusinessDirectory(defaultScope),
                Path.Combine(DataDirectory.Official, "business", "asia"),
                StringComparison.OrdinalIgnoreCase),
            "1) 业务库落在 <数据目录>/business/<服区>/ 子目录");

        BusinessStoreFixtures.Prepare();
        try
        {
            ScopesAndPaths(check);
            NewDatabase(check);
            NewerSchema(check);
            OlderSchema(check);
            BusinessStoreSnapshotAssertions.Run(check);
            BusinessStoreMigrationAssertions.Run(check);
            LibraryRefusals(check);
        }
        finally
        {
            BusinessStoreFixtures.Cleanup();
        }
    }

    /// <summary>①路径与作用域：非法一律拒，两服区不串库，非默认档案不落正式目录。</summary>
    private static void ScopesAndPaths(Action<bool, string> check)
    {
        foreach (var id in new[] { "", "AB", "../x", "con", "short", "0123456789abcdef0123456789abcdef0", "1234-5678", @"C:\x" })
        {
            check(BusinessStoreTestHelpers.ReasonOf(() => AccountPaths.Create(id, "asia")) == "account-invalid", $"1) 非法档案 ID 被拒：\"{id}\"");
        }

        foreach (var region in new[] { "", "a", "A B", "nul", "../x", "asia/eu", "asia?" })
        {
            check(
                BusinessStoreTestHelpers.ReasonOf(() => AccountPaths.Create("0123456789abcdef", region)) == "region-invalid",
                $"1) 非法服区 ID 被拒：\"{region}\"");
        }

        var defaultScope = AccountPaths.Create(AccountPaths.DefaultAccountId, "asia");
        check(BusinessStoreTestHelpers.ReasonOf(() => AccountPaths.DatabasePath(defaultScope, "Gacha!")) == "kind-invalid", "1) 非法库种类被拒");
        check(AccountPaths.Create(AccountPaths.DefaultAccountId, "ASIA").RegionId == "asia", "1) 服区 ID 归一化为小写");

        var random = AccountPaths.NewAccountId();
        check(random.Length == 16 && random.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'), "1) 新档案 ID 是 16 位小写十六进制");
        check(AccountPaths.NewAccountId() != random, "1) 两次生成的档案 ID 不相同");

        var asia = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "asia");
        var europe = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "europe");
        check(!AccountPaths.IsSameScope(asia, europe), "1) 不同服区不是同一作用域");
        check(
            !string.Equals(
                BusinessStoreFixtures.PathOf(asia, BusinessStoreTestHelpers.Kind),
                BusinessStoreFixtures.PathOf(europe, BusinessStoreTestHelpers.Kind),
                StringComparison.OrdinalIgnoreCase),
            "1) 两个服区的库文件路径不同（不串库）");

        var account = AccountPaths.NewAccountId();
        var root = AccountPaths.Root(BusinessStoreFixtures.Scope(account, "asia"));
        check(
            string.Equals(root, Path.Combine(AccountPaths.AccountsRoot, account), StringComparison.OrdinalIgnoreCase),
            "1) 非默认档案落在 worker/accounts/<档案 ID>");
        check(
            root.StartsWith(BusinessStoreFixtures.Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            "1) 用例只写临时目录（没碰正式数据目录）");
    }

    /// <summary>②新库：首开建 meta，二开幂等，业务写入计入 write_commits。</summary>
    private static void NewDatabase(Action<bool, string> check)
    {
        var scope = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "newdb");
        var path = BusinessStoreFixtures.PathOf(scope, BusinessStoreTestHelpers.Kind);
        var opened = BusinessStore.Open(scope, BusinessStoreTestHelpers.Kind, BusinessStoreFixtures.Log);
        if (opened.Store is not { } store)
        {
            check(false, $"2) 新库打开成功（被拒：{opened.Refusal ?? "无原因"}）");
            return;
        }

        check(opened.Refusal is null, "2) 新库打开成功且没有拒绝原因");
        check(!store.ReadOnly && !store.NeedsMigration && store.Degraded is null, "2) 新库可写、无需迁移、无降级");
        check(store.Meta("schema_version") == "1", "2) 新库写入 schema_version=1");
        check(!string.IsNullOrWhiteSpace(store.Meta("created_at")), "2) 新库写入 created_at");
        check(store.Meta("kind") == BusinessStoreTestHelpers.Kind, "2) 新库写入 kind");
        check(File.Exists(path), "2) 库文件落在 <业务目录>/gacha.db");
        check(store.WriteCommits == 0, "2) 新库还没有业务提交");

        _ = store.Read(db =>
        {
            BusinessStoreFixtures.Exec(
                db, $"CREATE TABLE {BusinessStoreFixtures.RollTable}(id INTEGER PRIMARY KEY, item TEXT NOT NULL);");
            return 0;
        });

        using (var write = store.BeginWrite())
        {
            BusinessStoreFixtures.Exec(
                write.Connection, $"INSERT INTO {BusinessStoreFixtures.RollTable}(id,item) VALUES(1,'a'),(2,'b');");
            _ = write.Transaction;
            write.Commit();
        }

        check(store.WriteCommits == 1, "2) 一次业务提交把 write_commits 记成 1");
        var rows = store.CountRows();
        check(rows > 2, "2) 行数统计覆盖全部用户表（含 business_meta）");
        var version = store.Meta("schema_version");
        store.Dispose();

        var again = BusinessStore.Open(scope, BusinessStoreTestHelpers.Kind, BusinessStoreFixtures.Log);
        if (again.Store is not { } second)
        {
            check(false, $"2) 二次打开成功（被拒：{again.Refusal ?? "无原因"}）");
            return;
        }

        using (second)
        {
            check(second.Meta("schema_version") == version, "2) 二次打开不改 schema_version（幂等）");
            check(second.WriteCommits == 1, "2) 二次打开保留业务提交计数");
            check(second.CountRows() == rows, "2) 二次打开行数不变");
        }
    }

    /// <summary>③高版本库：只读兼容，任何写都被具名拒绝。</summary>
    private static void NewerSchema(Action<bool, string> check)
    {
        var scope = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "newer");
        var path = BusinessStoreFixtures.PathOf(scope, BusinessStoreTestHelpers.Kind);
        BusinessStoreFixtures.CreateSeed(path, rows: 4);
        BusinessStoreFixtures.SetSchemaVersion(path, 2);

        var opened = BusinessStore.Open(scope, BusinessStoreTestHelpers.Kind, BusinessStoreFixtures.Log);
        if (opened.Store is not { } store)
        {
            check(false, $"3) 高版本库仍能打开（被拒：{opened.Refusal ?? "无原因"}）");
            return;
        }

        using (store)
        {
            check(opened.ReadOnly, "3) 高版本库标记为只读");
            check(!opened.NeedsMigration, "3) 高版本库不要求迁移（程序不擅自升库）");
            check(
                opened.Degraded == "business-schema-newer:2",
                $"3) 降级原因 = business-schema-newer:2（实际 {opened.Degraded ?? "空"}）");
            check(
                store.Read(db => BusinessStoreFixtures.ScalarLong(db, $"SELECT count(*) FROM {BusinessStoreFixtures.RollTable};")) == 4,
                "3) 只读库仍能读到全部业务行");
            check(
                BusinessStoreTestHelpers.ReasonOf(() => { using var write = store.BeginWrite(); }) == "business-schema-newer:2",
                "3) 高版本库写入被具名拒绝");
        }
    }

    /// <summary>④低版本库：要求迁移、拒写；迁移之后能正常写。</summary>
    private static void OlderSchema(Action<bool, string> check)
    {
        var source = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "older1");
        var sourcePath = BusinessStoreFixtures.PathOf(source, BusinessStoreTestHelpers.Kind);
        BusinessStoreFixtures.CreateSeed(sourcePath, rows: 5, schemaVersion: 0);
        var sourceHash = BusinessStoreFixtures.Sha(sourcePath);

        var opened = BusinessStore.Open(source, BusinessStoreTestHelpers.Kind, BusinessStoreFixtures.Log);
        if (opened.Store is not { } store)
        {
            check(false, $"4) 低版本库能打开（被拒：{opened.Refusal ?? "无原因"}）");
            return;
        }

        using (store)
        {
            check(opened.NeedsMigration, "4) 低版本库标记为需要迁移");
            check(!opened.ReadOnly, "4) 低版本库本身不是只读（迁移后要能写）");
            check(
                opened.Degraded == "business-schema-older:0",
                $"4) 降级原因 = business-schema-older:0（实际 {opened.Degraded ?? "空"}）");
            check(
                BusinessStoreTestHelpers.ReasonOf(() => { using var write = store.BeginWrite(); }) == "business-schema-older:0",
                "4) 迁移前写入被具名拒绝");
        }

        var target = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "older2");
        var targetPath = BusinessStoreFixtures.PathOf(target, BusinessStoreTestHelpers.Kind);
        var report = BusinessStoreMigrator.Migrate(BusinessStoreTestHelpers.Request(source, target));
        check(report.Succeeded && report.Reason == "migration-succeeded", $"4) 低版本库迁移成功（{report.Reason}）");
        check(BusinessStoreFixtures.Sha(sourcePath) == sourceHash, "4) 迁移不改源库字节");
        check(BusinessStoreFixtures.CountRowsOf(targetPath) == 5, "4) 迁移后目标库行数一致");

        var after = BusinessStore.Open(target, BusinessStoreTestHelpers.Kind, BusinessStoreFixtures.Log);
        if (after.Store is not { } migrated)
        {
            check(false, $"4) 迁移后目标库能打开（被拒：{after.Refusal ?? "无原因"}）");
            return;
        }

        using (migrated)
        {
            check(!migrated.NeedsMigration && !migrated.ReadOnly, "4) 迁移后目标库可写");
            check(
                migrated.Meta("schema_version") == BusinessStore.SchemaVersion.ToString(CultureInfo.InvariantCulture),
                "4) 迁移把 schema_version 抬到当前版本");
            check(migrated.Meta("migrated_at") is not null, "4) 迁移写入 migrated_at");
            using (var write = migrated.BeginWrite())
            {
                BusinessStoreFixtures.Exec(
                    write.Connection, $"INSERT INTO {BusinessStoreFixtures.RollTable}(id,item) VALUES(99,'after-migration');");
                _ = write.Transaction;
                write.Commit();
            }

            check(BusinessStoreFixtures.CountRowsOf(targetPath) == 6, "4) 迁移后写入成功（行数 5 → 6）");
        }
    }

    /// <summary>⑫只读兼容/损坏：乱码库只留证不重建，陌生库不被接管。</summary>
    private static void LibraryRefusals(Action<bool, string> check)
    {
        var scope = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "corrupt");
        var path = BusinessStoreFixtures.PathOf(scope, BusinessStoreTestHelpers.Kind);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes("这不是 SQLite 数据库：" + new string('x', 4096)));
        var hashBefore = BusinessStoreFixtures.Sha(path);

        var opened = BusinessStore.Open(scope, BusinessStoreTestHelpers.Kind, BusinessStoreFixtures.Log);
        check(opened.Refusal == "business-db-corrupt", $"12) 乱码库报 business-db-corrupt（实际 {opened.Refusal ?? "无"}）");
        check(opened.Store is null, "12) 损坏库不返回句柄");
        check(BusinessStoreFixtures.Sha(path) == hashBefore, "12) 损坏库文件哈希不变（只留证不重建）");
        check(!File.Exists(BusinessStoreFrozen.PathFor(path)), "12) 损坏库不会被自动冻结顶替（交由人工处置）");

        var foreign = BusinessStoreFixtures.Scope(AccountPaths.DefaultAccountId, "foreign");
        var foreignPath = BusinessStoreFixtures.PathOf(foreign, BusinessStoreKinds.Home);
        BusinessStoreFixtures.CreateSeed(foreignPath, rows: 1);
        BusinessStoreTestHelpers.ExecOnFile(foreignPath, "DROP TABLE business_meta;");
        var foreignOpen = BusinessStore.Open(foreign, BusinessStoreKinds.Home, BusinessStoreFixtures.Log);
        check(
            foreignOpen.Refusal == "business-db-foreign",
            $"12) 没有 business_meta 的库拒绝接管（实际 {foreignOpen.Refusal ?? "无"}）");
    }
}
