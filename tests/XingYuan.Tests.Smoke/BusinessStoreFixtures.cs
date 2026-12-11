using System.Globalization;
using Microsoft.Data.Sqlite;
using XingYuan.Core.Hosting;
using XingYuan.Core.Logging;
using XingYuan.Core.Storage;

/// <summary>
/// P3 业务库门禁的夹具：临时套件目录、作用域、种子库、裸连接。
/// <para>
/// 硬约束（总纲不变式 21）：用例只跑临时目录。传了 <c>--data</c> 且指向正式数据目录时，
/// 套件根退到系统临时目录——宁可换地方跑，也不碰用户的正式库。
/// </para>
/// </summary>
internal static class BusinessStoreFixtures
{
    /// <summary>种子库里的业务表名。</summary>
    internal const string RollTable = "rolls";

    private static bool _prepared;

    /// <summary>本次运行的套件根目录。</summary>
    internal static string Root { get; private set; } = string.Empty;

    internal static string LogDirectory => Path.Combine(Root, "logs");

    internal static AgentLog Log { get; private set; } = null!;

    /// <summary>
    /// 开跑前准备：清空套件目录、把 <see cref="AccountPaths"/> 的产品根指到临时目录。
    /// 所有路径换算走 <see cref="AccountPaths"/>，不碰 <see cref="DataDirectory"/> 与运行台账。
    /// </summary>
    internal static void Prepare()
    {
        var preferred = Path.Combine(TestPaths.DataDir, "business-suite");
        Root = IsInside(preferred, DataDirectory.Official)
            ? Path.Combine(Path.GetTempPath(), "xingyuan-p3-storage-" + Guid.NewGuid().ToString("N")[..8])
            : preferred;

        if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        Directory.CreateDirectory(LogDirectory);
        AccountPaths.UseProductRoot(Path.Combine(Root, "product"));
        Log = new AgentLog(LogDirectory, "p3-storage", recentLimit: 200, toConsole: false);
        _prepared = true;
    }

    /// <summary>收尾：恢复默认产品根（否则后续断言会算错路径）并删掉临时目录。</summary>
    internal static void Cleanup()
    {
        AccountPaths.UseProductRoot(null);
        if (!_prepared) return;
        _prepared = false;
        Log.Dispose();
        try
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 删不掉不算用例失败，但必须说清楚留了什么，下次排查看得到。
            Console.WriteLine($"  note 套件临时目录未能删除（{ex.Message}）：{Root}");
        }
    }

    /// <summary>按档案 + 服区造一个作用域（非法值由 <see cref="AccountPaths.Create"/> 抛具名异常）。</summary>
    internal static AccountScope Scope(string accountId, string regionId = "asia")
        => AccountPaths.Create(accountId, regionId);

    internal static string PathOf(AccountScope scope, string kind) => AccountPaths.DatabasePath(scope, kind);

    /// <summary>
    /// 造一个「已经用过一段时间」的业务库：WAL 模式 + meta 齐 + 业务表有数据。
    /// <para>
    /// 刻意用裸 SQL 而不是 <c>BeginWrite()</c>：后者会累加 <c>write_commits</c>，
    /// 那个字段是「目标库已脏」的判据，种子数据不该把它点亮。
    /// </para>
    /// </summary>
    internal static void CreateSeed(string databasePath, int rows, int schemaVersion = 1)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        using (var db = OpenBare(databasePath))
        {
            Exec(db, "PRAGMA journal_mode=WAL;");
            Exec(db, "CREATE TABLE business_meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);");
            Exec(
                db,
                "INSERT INTO business_meta(key,value) VALUES" +
                $"('schema_version','{schemaVersion.ToString(CultureInfo.InvariantCulture)}')," +
                $"('created_at','{DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture)}')," +
                "('kind','gacha');");
            Exec(db, $"CREATE TABLE \"{RollTable}\"(id INTEGER PRIMARY KEY, item TEXT NOT NULL);");
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"INSERT INTO \"{RollTable}\"(id,item) VALUES($id,$item);";
            var id = cmd.Parameters.Add("$id", SqliteType.Integer);
            var item = cmd.Parameters.Add("$item", SqliteType.Text);
            for (var i = 1; i <= rows; i++)
            {
                id.Value = i;
                item.Value = "seed-" + i.ToString(CultureInfo.InvariantCulture);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }

        // 关连接时 SQLite 会把 WAL 咽回主库并删掉 -wal，所以这里的哈希可直接用于「源库没被改动」断言。
    }

    /// <summary>把 <c>schema_version</c> 改成指定值（模拟更高/更低版本的库）。</summary>
    internal static void SetSchemaVersion(string databasePath, int version)
    {
        using var db = OpenBare(databasePath);
        Exec(db, $"UPDATE business_meta SET value='{version.ToString(CultureInfo.InvariantCulture)}' WHERE key='schema_version';");
    }

    /// <summary>拿一个外部连接并占住写事务（模拟另一个进程正在写）：checkpoint 会因此报 busy。</summary>
    internal static SqliteConnection HoldWriteTransaction(string databasePath)
    {
        var db = OpenBare(databasePath);
        Exec(db, "BEGIN IMMEDIATE;");
        return db;
    }

    /// <summary>裸连接：不走连接池，否则句柄会挡住后面的 <c>File.Replace</c>。</summary>
    internal static SqliteConnection OpenBare(string databasePath, bool readOnly = false, int busySeconds = 5)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            // ReadWriteCreate：夹具既要开已有库，也要能建新种子库；只读分支保持 ReadOnly。
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = busySeconds,
        }.ToString());
        connection.Open();
        return connection;
    }

    internal static void Exec(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    internal static long ScalarLong(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
    }

    internal static string? ScalarText(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()?.ToString();
    }

    /// <summary>文件里的业务行数（表不存在算 0，不进异常）。</summary>
    internal static long CountRowsOf(string databasePath, string table = RollTable)
        => ScalarLongOn(databasePath, $"SELECT count(*) FROM sqlite_master WHERE type='table' AND name='{table}';") == 0
            ? 0
            : ScalarLongOn(databasePath, $"SELECT count(*) FROM \"{table}\";");

    internal static long ScalarLongOn(string databasePath, string sql)
    {
        using var db = OpenBare(databasePath, readOnly: true);
        return ScalarLong(db, sql);
    }

    internal static string? ReadMeta(string databasePath, string key)
    {
        using var db = OpenBare(databasePath, readOnly: true);
        var hasMeta = ScalarLong(db, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='business_meta';") > 0;
        if (!hasMeta) return null;
        using var command = db.CreateCommand();
        command.CommandText = "SELECT value FROM business_meta WHERE key=$key;";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar()?.ToString();
    }

    internal static string Sha(string path) => BusinessStoreHashing.Sha256(path);

    /// <summary>路径是否落在某个目录内部（用于「别碰正式库」的判定）。</summary>
    private static bool IsInside(string candidate, string parent)
    {
        static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var inside = Normalize(candidate);
        var root = Normalize(parent);
        return string.Equals(inside, root, StringComparison.OrdinalIgnoreCase)
               || inside.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
