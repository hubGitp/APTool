using System.Diagnostics;
using Microsoft.Data.Sqlite;
using XingYuan.Core.Logging;
using XingYuan.Core.Storage;
using XingYuan.Core.Tasks;

/// <summary>
/// 1-9 的「降级 / 结构门槛 / 分批导入」门禁。这些用例只对 SQLite 有意义（或者两者共用同一个数据目录），
/// 与双实现语义断言分开放：那边验「同一条事实两个实现读出来一样」，这边验「库坏了/版本不对/文件很多时
/// 还能不能按不变式 20 收场」。
/// </summary>
internal static class RunStoreFallbackAssertions
{
    private const string TaskId = "assert.store";

    /// <summary>入口：每个用例各用独立临时目录，互不干扰。</summary>
    public static void Run(Action<bool, string> check)
    {
        // 不变式 20：健康库不许被误隔离；坏库必须改名留证并退回 JSONL。
        FallbackOnCorrupt(check);

        // 同上，但坏在「页级」而不是「根本不是库」：没有 -wal 残留时也必须发现。
        PageCorruptWithoutWal(check);

        // 库结构版本高于本程序：不许按自己的结构硬写。
        SchemaTooNew(check);

        // meta 表长成别的形状（不是本程序写的库）：按「结构不认识」拒绝，不许猜版本号。
        ForeignMeta(check);

        // 读路径撞上坏库：RecentRuns 不许把 QueryState 整条打死。
        RecentRunsSurvivesBrokenDb(check);

        // 分批导入：预算内导一批、游标续导、导完才写「已导入」。
        ImportResumesFromCursor(check);

        // 单写者：App 侧一行存储代码都不许有（开发态与发布态的行为必须一致）。
        AppNeverTouchesStore(check);
    }

    /// <summary>
    /// 单写者门禁（打包一致性）。发布脚本会把 App 侧的 <c>e_sqlite3.dll</c> 全部剥掉，让「App 误开库」
    /// 在包里立刻 DllNotFound；但开发态的 App 目录里 Worker 和 App 同处一栏（Worker 必须留着原生库），
    /// 所以同样的误加代码在开发/测试态能跑通、打包后才炸——方向恰好是最危险的那种分叉。
    ///
    /// 这里退一步守住源码：App 程序集不许出现任何存储类型名。它抓不住运行时反射，但挡得住
    /// 「顺手在 App 里 new 一个 SqliteRunStore」这类真实写法，且开发态就会红。
    /// </summary>
    private static void AppNeverTouchesStore(Action<bool, string> check)
    {
        var appDir = FindRepoDir(Path.Combine("src", "XingYuan.App"));
        if (appDir is null)
        {
            // 找不到仓库源码（例如在发布目录里跑测试）就不瞎猜：这条门禁只属于源码树。
            check(true, "[single-writer] 未找到 src/XingYuan.App 源码目录，跳过 App 侧存储引用检查");
            return;
        }

        string[] forbidden = { "SqliteRunStore", "JsonlRunStore", "RunLedgerStores", "IRunLedgerStore", "Microsoft.Data.Sqlite" };
        var hits = new List<string>();
        foreach (var file in Directory.GetFiles(appDir, "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            foreach (var word in forbidden)
            {
                if (text.Contains(word, StringComparison.Ordinal)) hits.Add($"{Path.GetFileName(file)}:{word}");
            }
        }

        check(hits.Count == 0,
            $"[single-writer] App 侧不引用存储栈（{string.Join(",", hits)}）——只有 Worker 允许开库");
    }

    /// <summary>从测试输出目录往上找仓库里的相对目录；找不到返回 null（发布态跑测试是正常情况）。</summary>
    private static string? FindRepoDir(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }

        return null;
    }

    /// <summary>
    /// 降级路径的门禁。这里只验外部可见的三件事：还跑在 sqlite 上吗、自述的降级原因是什么、
    /// 坏库是“改名留证”还是“直接没了”。误隔离会把用户历史整段藏起来，比报错更难查。
    /// </summary>
    private static void FallbackOnCorrupt(Action<bool, string> check)
    {
        var log = TestLog("xy-store-fallback-logs");

        var healthy = TempDir("xy-fallback-ok");
        try
        {
            // 健康库连开两次：不能因为“上一次有连接”就被当成可疑库改名。
            RunLedgerStores.Open(log, healthy, null).Store.Dispose();
            var again = RunLedgerStores.Open(log, healthy, null);
            var strays = Directory.GetFiles(healthy, "runs.db.corrupt-*").Length;
            check(again.Store.Info.Kind == RunLedgerKinds.Sqlite && again.Degraded is null && strays == 0,
                $"[fallback] 健康库二次打开仍是 sqlite 且没有误隔离（kind={again.Store.Info.Kind} degraded={again.Degraded} 隔离={strays}）");
            again.Store.Dispose();
        }
        finally
        {
            Cleanup(healthy);
        }

        var broken = TempDir("xy-fallback-bad");
        try
        {
            var dbPath = Path.Combine(broken, "runs.db");
            // 9 个字节的垃圾：连 SQLite 头都不全，走 SQLITE_NOTADB 那条路。
            File.WriteAllBytes(dbPath, new byte[] { 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08 });
            var opened = RunLedgerStores.Open(log, broken, null);
            var quarantined = Directory.GetFiles(broken, "runs.db.corrupt-*").Length;
            var moved = !File.Exists(dbPath);
            check(opened.Store.Info.Kind == RunLedgerKinds.Jsonl && opened.Degraded == "db-corrupt",
                $"[fallback] 坏库降级到 JSONL 并自述原因（kind={opened.Store.Info.Kind} degraded={opened.Degraded ?? "-"}）");
            check(quarantined == 1 && moved,
                $"[fallback] 坏库改名留证而不是删掉（corrupt={quarantined} 原路径已移走={moved}）");
            opened.Store.Dispose();
        }
        finally
        {
            Cleanup(broken);
        }
    }

    /// <summary>
    /// 页级损坏、且 <c>-wal</c>/<c>-shm</c> 都不在盘上（上一进程正常收过尾、之后被外部工具/坏扇区写坏）。
    /// 这种库能通过 <c>SELECT count(*) FROM sqlite_master</c> 探活、甚至能写入，只有 <c>quick_check</c> 看得见。
    /// 不变式 20 要求「写第一条之前」发现，所以开库必须无条件全扫——这条就是那个判据的回归门禁。
    /// </summary>
    private static void PageCorruptWithoutWal(Action<bool, string> check)
    {
        var dir = TempDir("xy-fallback-page");
        try
        {
            var dbPath = Path.Combine(dir, "runs.db");
            using (var store = SqliteRunStore.Open(dbPath))
            {
                store.RunStarted(TaskId, "page-run");
                for (var i = 0; i < 400; i++) store.Step("page-run", $"s{i:000}", TaskRunStatus.Succeeded);
                store.RunFinished("page-run", TaskRunStatus.Succeeded);
            }

            // Dispose 里的 checkpoint(TRUNCATE) + 关闭会把 -wal/-shm 收干净；确认这一点，
            // 否则下面打的坏页会被 WAL 回放盖住，用例就退化成“测了个别的东西”。
            var walLeft = File.Exists(dbPath + "-wal") || File.Exists(dbPath + "-shm");
            check(!walLeft, $"页损坏用例的前置成立：库里没有残留 -wal/-shm（walLeft={walLeft}）");

            CorruptMiddlePage(dbPath);

            var log = TestLog("xy-store-page-logs");
            var opened = RunLedgerStores.Open(log, dir, null);
            var quarantined = Directory.GetFiles(dir, "runs.db.corrupt-*").Length;
            check(opened.Store.Info.Kind == RunLedgerKinds.Jsonl && opened.Degraded == "db-corrupt" && quarantined == 1,
                $"[fallback] 无 WAL 的页损坏库也被 quick_check 抓住并留证（kind={opened.Store.Info.Kind} degraded={opened.Degraded ?? "-"} 隔离={quarantined}）");
            opened.Store.Dispose();
        }
        finally
        {
            Cleanup(dir);
        }
    }

    /// <summary>把文件中部一整块写成固定字节：模拟坏扇区 / 半截拷贝，落在数据页上而不是空闲页。</summary>
    private static void CorruptMiddlePage(string dbPath)
    {
        var size = new FileInfo(dbPath).Length;
        using var stream = new FileStream(dbPath, FileMode.Open, FileAccess.Write, FileShare.None);
        stream.Seek(size / 2, SeekOrigin.Begin);
        var junk = new byte[4096];
        for (var i = 0; i < junk.Length; i++) junk[i] = (byte)(i % 251);
        stream.Write(junk, 0, junk.Length);
    }

    /// <summary>
    /// 下一批的库被本程序打开：结构已经变过，`CREATE TABLE IF NOT EXISTS` 对它是静默无效的，
    /// 按自己的结构硬写只会把用户数据写坏。必须读出版本、拒绝，并按「损坏留证」改名后退回 JSONL。
    /// </summary>
    private static void SchemaTooNew(Action<bool, string> check)
    {
        var dir = TempDir("xy-schema");
        try
        {
            var dbPath = Path.Combine(dir, "runs.db");
            using (var store = SqliteRunStore.Open(dbPath))
            {
                store.RunStarted(TaskId, "v1-run");
                store.Step("v1-run", "s0", TaskRunStatus.Succeeded);
                store.SetMeta("schema_version", "999");
            }

            var opened = RunLedgerStores.Open(TestLog("xy-store-schema-logs"), dir, null);
            var quarantined = Directory.GetFiles(dir, "runs.db.corrupt-*").Length;
            check(opened.Store.Info.Kind == RunLedgerKinds.Jsonl && opened.Degraded == "db-corrupt" && quarantined == 1,
                $"[sqlite] schema_version 高于本程序时降级并留证（kind={opened.Store.Info.Kind} degraded={opened.Degraded} 隔离={quarantined}）");
            opened.Store.Dispose();
        }
        finally
        {
            Cleanup(dir);
        }
    }

    /// <summary>
    /// <c>meta</c> 表在、但列不是 <c>key/value</c>：这不是本程序写的库。按「结构不认识」拒绝并留证，
    /// 绝不能带着一份陌生的 meta 去猜版本号、更不许往里面塞 runs/steps。
    /// </summary>
    private static void ForeignMeta(Action<bool, string> check)
    {
        var dir = TempDir("xy-foreign-meta");
        try
        {
            var dbPath = Path.Combine(dir, "runs.db");
            using (var db = RawConnect(dbPath))
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = "CREATE TABLE meta(name TEXT PRIMARY KEY, payload TEXT);" +
                    "INSERT INTO meta VALUES('schema_version','1');";
                cmd.ExecuteNonQuery();
            }

            var opened = RunLedgerStores.Open(TestLog("xy-store-foreign-logs"), dir, null);
            var quarantined = Directory.GetFiles(dir, "runs.db.corrupt-*").Length;
            check(opened.Store.Info.Kind == RunLedgerKinds.Jsonl && opened.Degraded == "db-corrupt" && quarantined == 1,
                $"[sqlite] meta 结构陌生时拒绝并留证（kind={opened.Store.Info.Kind} degraded={opened.Degraded ?? "-"} 隔离={quarantined}）");
            opened.Store.Dispose();
        }
        finally
        {
            Cleanup(dir);
        }
    }

    /// <summary>
    /// 读路径撞上坏库：<see cref="IRunLedgerStore.RecentRuns"/> 挂在 <c>QueryState</c> 上、每秒被问一次，
    /// 抛出去就是状态卡 /「继续上次」/ 链进度一起哑（而进程还活着）。必须返回空列表 + 就地标降级。
    /// 这里用「另一个连接把 steps 表删掉」制造一次持续的读失败——比打坏页更确定，不依赖页布局。
    /// </summary>
    private static void RecentRunsSurvivesBrokenDb(Action<bool, string> check)
    {
        var dir = TempDir("xy-read-broken");
        try
        {
            var dbPath = Path.Combine(dir, "runs.db");
            using var store = SqliteRunStore.Open(dbPath);
            store.RunStarted(TaskId, "alive");
            store.Step("alive", "s0", TaskRunStatus.Succeeded);

            using (var db = RawConnect(dbPath))
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = "PRAGMA busy_timeout=5000; DROP TABLE steps;";
                cmd.ExecuteNonQuery();
            }

            IReadOnlyList<RunSummary> result = Array.Empty<RunSummary>();
            var threw = string.Empty;
            try
            {
                result = store.RecentRuns(5);
            }
            catch (Exception ex)
            {
                threw = $"{ex.GetType().Name}: {ex.Message}";
            }

            check(threw.Length == 0 && result.Count == 0,
                $"[sqlite] 读失败时 RecentRuns 不抛、返回空表（rows={result.Count} threw={threw}）");
            check(store.Info.Fallback == "recent-runs-unreadable",
                $"[sqlite] 读失败就地标降级（storageFallback={store.Info.Fallback ?? "-"}）");
        }
        finally
        {
            Cleanup(dir);
        }
    }

    /// <summary>
    /// 分批导入的门禁。实测 1558 份要 ~6 s，一次导完会顶穿 10 秒握手，所以改成「预算内导一批 +
    /// 游标续导」。这里不去赌真实计时，直接把游标预置成“上次导到中间就退出了”，验三件外部可见的事：
    /// 剩下的真的导进来了、有没有重复导、导完是否落“已导入”从而下次彻底跳过。
    ///
    /// 另外守一条回归：**游标之外的文件一份都不许丢**。旧写法先 <c>Take(MaxImportFiles)</c> 再按游标过滤，
    /// 文件数超过上限时更旧的那批永远进不来，而日志还写着“按需再导”。
    /// </summary>
    private static void ImportResumesFromCursor(Action<bool, string> check)
    {
        var dataDir = TempDir("xy-import-cursor");
        var runsDir = Path.Combine(dataDir, "runs");
        Directory.CreateDirectory(runsDir);
        try
        {
            // 40 份，文件名与真实台账同形（时间戳前缀，序数排就是时间序）。
            using (var jsonl = new JsonlRunStore(runsDir))
            {
                for (var i = 0; i < 40; i++)
                {
                    var runId = $"20260101-0000{i:00}-cursor-{i:00}";
                    jsonl.RunStarted(TaskId, runId);
                    jsonl.Step(runId, "s0", TaskRunStatus.Succeeded);
                    jsonl.RunFinished(runId, TaskRunStatus.Succeeded);
                }
            }

            var dbPath = Path.Combine(dataDir, "runs.db");
            const string cursorName = "20260101-000020-cursor-20.jsonl";
            using (var seed = SqliteRunStore.Open(dbPath))
            {
                // 预置游标 = 假装“最新的 20 份上次已经导过了”。键名与实现里的私有常量一致。
                seed.SetMeta("jsonl_import_cursor", cursorName);
            }

            var log = TestLog("xy-store-cursor-logs");
            var first = RunLedgerStores.Open(log, dataDir, null);
            var imported = first.ImportedRuns;
            var rows = first.Report.Runs;
            first.Store.Dispose();

            check(imported == 20 && rows == 20,
                $"[sqlite] 游标之后的 20 份续导进来且不重复（imported={imported} 库内={rows}）");

            var again = RunLedgerStores.Open(log, dataDir, null);
            check(again.ImportedRuns == 0,
                $"[sqlite] 导完后下次启动不再扫（imported={again.ImportedRuns}）");
            again.Store.Dispose();
        }
        finally
        {
            Cleanup(dataDir);
        }
    }

    private static AgentLog TestLog(string folder) => new(
        Path.Combine(Path.GetTempPath(), folder), "test", recentLimit: 50, toConsole: false);

    private static string TempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>旁路连接：只给断言造现场用（删表、写陌生 schema），与产品连接无关。</summary>
    private static SqliteConnection RawConnect(string dbPath)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Pooling = false,
            DefaultTimeout = 5,
        }.ToString());
        db.Open();
        return db;
    }

    private static void Cleanup(string dir)
    {
        // 清理失败无所谓：临时目录名带 GUID，不会撞别人的用例。
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
