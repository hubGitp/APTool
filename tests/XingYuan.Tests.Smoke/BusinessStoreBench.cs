using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using XingYuan.Core.Storage;

/// <summary>
/// <c>--p3-bench=p3-storage</c>：共享业务库存储组件的耗时与体积基线。
/// <para>
/// 只记录、不判定。判定权在 <see cref="BusinessStoreAssertions"/> 的门禁用例里，
/// 这里最多在明显越界（迁移 20 万行超过 10 秒）时打一行 WARN——基线的作用是
/// 「以后能对比」，不是「今天拦住人」。
/// </para>
/// </summary>
internal static class BusinessStoreBench
{
    private const int SeedRows = 100_000;
    private const int MigrationRows = 200_000;
    private const int WriteRows = 1_000;
    private const int WriteRounds = 20;

    /// <summary>迁移 20 万行的宽松上限：超过就说明这条路上有性能事故，值得看一眼。</summary>
    private const double MigrationWarnMs = 10_000;

    // 档案名必须满足 AccountPaths 的 ^[a-z0-9]{8,32}$。
    private const string BenchAccount = "bench0001";
    private const string MigrateSourceAccount = "bench0002";
    private const string MigrateTargetAccount = "bench0003";

    /// <summary>返回退出码：0 正常跑完；1 基准自身没跑起来（打不开库、迁移失败等）。</summary>
    internal static int Run()
    {
        Console.WriteLine("== P3 基准 · 共享业务库存储组件（p3-storage） ==");
        Console.WriteLine(
            $"机器 {Environment.MachineName} · {RuntimeInformation.OSDescription} · "
            + $"{RuntimeInformation.FrameworkDescription} · 逻辑核 {Environment.ProcessorCount}");
        Console.WriteLine($"构建 {InformationalVersion()}");

        try
        {
            return Measure();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 基准跑不完必须说清楚，绝不能打印一份半成品数字让人当成基线。
            Console.WriteLine($"基准未跑完：{ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            BusinessStoreFixtures.Cleanup();
        }
    }

    private static int Measure()
    {
        BusinessStoreFixtures.Prepare();
        var scope = BusinessStoreFixtures.Scope(BenchAccount);
        var databasePath = BusinessStoreFixtures.PathOf(scope, BusinessStoreKinds.Gacha);

        var seedWatch = Stopwatch.StartNew();
        BusinessStoreFixtures.CreateSeed(databasePath, SeedRows);
        seedWatch.Stop();

        // 冷启动：建目录 + 打开 + quick_check 全扫 + 版本检查。
        var openWatch = Stopwatch.StartNew();
        var opened = BusinessStore.Open(scope, BusinessStoreKinds.Gacha, BusinessStoreFixtures.Log);
        openWatch.Stop();
        if (opened.Store is not { } store)
        {
            Console.WriteLine($"打开失败（{opened.Refusal ?? "无原因"}），基准无法继续。");
            return 1;
        }

        using (store)
        {
            var (writeP50, writeP95, writeRounds) = MeasureWrite(store);

            var (checkpointMs, errors, walBefore) = MeasureCheckpoint(databasePath);

            var snapshotPath = Path.Combine(BusinessStoreFixtures.Root, "snapshot.db");
            var snapshotWatch = Stopwatch.StartNew();
            var snapshot = store.CreateSnapshot(snapshotPath);
            snapshotWatch.Stop();

            var (latchHoldMs, latchRejectMs, latchReason) = MeasureLatch(databasePath);

            var migrateSource = BusinessStoreFixtures.Scope(MigrateSourceAccount);
            BusinessStoreFixtures.CreateSeed(
                BusinessStoreFixtures.PathOf(migrateSource, BusinessStoreKinds.Gacha), MigrationRows);

            var migrateTarget = BusinessStoreFixtures.Scope(MigrateTargetAccount);
            var targetPath = BusinessStoreFixtures.PathOf(migrateTarget, BusinessStoreKinds.Gacha);
            var migrateWatch = Stopwatch.StartNew();
            var report = BusinessStoreMigrator.Migrate(new BusinessMigrationRequest
            {
                Source = migrateSource,
                SourceKind = BusinessStoreKinds.Gacha,
                Target = migrateTarget,
                TargetKind = BusinessStoreKinds.Gacha,
                LatchTimeout = TimeSpan.FromSeconds(5),
                Log = BusinessStoreFixtures.Log,
            });
            migrateWatch.Stop();

            var migrateMs = Math.Round(migrateWatch.Elapsed.TotalMilliseconds, 1);
            var targetRows = BusinessStoreFixtures.CountRowsOf(targetPath);
            Console.WriteLine(
                $"迁移 {MigrationRows} 行：{migrateMs} ms（{report.Reason}；报 RowsCopied={report.RowsCopied}，"
                + $"目标业务行 {targetRows}）");
            if (migrateMs > MigrationWarnMs)
            {
                Console.WriteLine($"  warn 迁移 {MigrationRows} 行超过 {MigrationWarnMs} ms，检查是否有别的进程压着库。");
            }

            var summary = new
            {
                suite = "p3-storage",
                machine = Environment.MachineName,
                os = RuntimeInformation.OSDescription,
                framework = RuntimeInformation.FrameworkDescription,
                cores = Environment.ProcessorCount,
                build = InformationalVersion(),
                seed_rows = SeedRows,
                seed_ms = Round(seedWatch.Elapsed.TotalMilliseconds),
                open_ms = Round(openWatch.Elapsed.TotalMilliseconds),
                write_rows = WriteRows,
                write_rounds = writeRounds,
                write_p50_ms = writeP50,
                write_p95_ms = writeP95,
                wal_bytes_before_checkpoint = walBefore,
                checkpoint_ms = checkpointMs,
                checkpoint_busy = errors,
                snapshot_ms = Round(snapshotWatch.Elapsed.TotalMilliseconds),
                snapshot_bytes = snapshot.Bytes,
                snapshot_sha256 = snapshot.Sha256,
                latch_hold_ms = latchHoldMs,
                latch_reject_ms = latchRejectMs,
                latch_reject_reason = latchReason,
                migration_rows = report.RowsCopied,
                migration_ok = report.Succeeded,
                migration_reason = report.Reason,
                migration_ms = migrateMs,
            };

            Console.WriteLine(JsonSerializer.Serialize(summary));
        }

        Console.WriteLine("P3 BENCH DONE");
        return 0;
    }

    /// <summary>单事务写 1000 行的耗时分布；第 0 轮当预热不进分位（首次提交要建 WAL 头）。</summary>
    private static (double P50, double P95, int Rounds) MeasureWrite(BusinessStore store)
    {
        var samples = new List<double>(WriteRounds);
        var nextId = (long)SeedRows;
        for (var round = 0; round <= WriteRounds; round++)
        {
            var watch = Stopwatch.StartNew();
            using (var write = store.BeginWrite())
            {
                using var command = write.Connection.CreateCommand();
                command.Transaction = write.Transaction;
                command.CommandText =
                    $"INSERT INTO \"{BusinessStoreFixtures.RollTable}\"(id,item) VALUES($id,$item);";
                var id = command.Parameters.Add("$id", SqliteType.Integer);
                var item = command.Parameters.Add("$item", SqliteType.Text);
                for (var i = 0; i < WriteRows; i++)
                {
                    nextId++;
                    id.Value = nextId;
                    item.Value = "bench-" + nextId.ToString(CultureInfo.InvariantCulture);
                    command.ExecuteNonQuery();
                }

                write.Commit();
            }

            watch.Stop();
            if (round > 0) samples.Add(watch.Elapsed.TotalMilliseconds);
        }

        return (Percentile(samples, 0.50), Percentile(samples, 0.95), samples.Count);
    }

    /// <summary>checkpoint(TRUNCATE) 的耗时与 busy 列；顺便记下 checkpoint 前的 -wal 体积。</summary>
    private static (double Ms, int Busy, long WalBefore) MeasureCheckpoint(string databasePath)
    {
        var walPath = databasePath + "-wal";
        var walBefore = File.Exists(walPath) ? new FileInfo(walPath).Length : 0L;

        var watch = Stopwatch.StartNew();
        int busy;
        using (var db = BusinessStoreFixtures.OpenBare(databasePath))
        {
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            busy = Convert.ToInt32(command.ExecuteScalar() ?? -1, CultureInfo.InvariantCulture);
        }

        watch.Stop();
        return (Round(watch.Elapsed.TotalMilliseconds), busy, walBefore);
    }

    /// <summary>门闩争抢：本进程先占住，再量第二次要多快被拒（同进程是信号量，跨进程是文件句柄）。</summary>
    private static (double HoldMs, double RejectMs, string Reason) MeasureLatch(string databasePath)
    {
        var holdWatch = Stopwatch.StartNew();
        using var held = BusinessStoreLatch.Acquire(databasePath, TimeSpan.FromSeconds(5), BusinessStoreFixtures.Log);
        holdWatch.Stop();

        var rejectWatch = Stopwatch.StartNew();
        var reason = BusinessStoreTestHelpers.ReasonOf(
            () => BusinessStoreLatch.Acquire(
                databasePath, TimeSpan.FromMilliseconds(200), BusinessStoreFixtures.Log).Dispose());
        rejectWatch.Stop();

        return (Round(holdWatch.Elapsed.TotalMilliseconds), Round(rejectWatch.Elapsed.TotalMilliseconds),
            reason ?? "none");
    }

    private static double Round(double value) => Math.Round(value, 1);

    private static double Percentile(List<double> samples, double fraction)
    {
        if (samples.Count == 0) return 0;
        var sorted = samples.OrderBy(v => v).ToList();
        var index = (int)Math.Ceiling(fraction * sorted.Count) - 1;
        return Round(sorted[Math.Clamp(index, 0, sorted.Count - 1)]);
    }

    private static string InformationalVersion()
    {
        var assembly = typeof(BusinessStore).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
               ?? assembly.GetName().Version?.ToString()
               ?? "unknown";
    }
}
