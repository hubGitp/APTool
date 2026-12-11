using System.Globalization;
using Microsoft.Data.Sqlite;

namespace XingYuan.Core.Storage;

/// <summary>
/// 业务库的 SQL 细节：建表、读 meta、checkpoint、quick_check、行数都收在这里，别处不写裸 SQL。
/// 放在独立文件是硬约束：<see cref="BusinessStore"/> 本体已经接近单文件 500 行的红线，
/// 再往里塞 SQL 只会让「打开逻辑」被淹没。
/// </summary>
internal static class BusinessStoreSql
{
    internal const string MetaSchema =
        "CREATE TABLE IF NOT EXISTS business_meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);";

    /// <summary>打开一条裸连接（迁移/校验里自用）。<c>Pooling=false</c>：关掉才不会把文件句柄留在池里挡住 File.Replace。</summary>
    internal static SqliteConnection OpenRaw(string databasePath, bool readOnly = false)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 5,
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

    internal static void ExecOn(SqliteConnection db, SqliteTransaction? tx, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.Transaction = tx;
        command.ExecuteNonQuery();
    }

    internal static string? Scalar(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()?.ToString();
    }

    internal static long ScalarLong(SqliteConnection db, string sql)
    {
        var text = Scalar(db, sql);
        return ParseLong(text);
    }

    internal static long ParseLong(string? text)
        => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

    internal static bool TableExists(SqliteConnection db, string table)
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name=$name;";
        command.Parameters.AddWithValue("$name", table);
        return Convert.ToInt64(command.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture) > 0;
    }

    internal static long CountUserTables(SqliteConnection db)
        => ScalarLong(db, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%';");

    /// <summary>库里的全部业务行数（所有用户表求和）。迁移报告里的「搬了多少行」用它，不看模块自己的 schema。</summary>
    internal static long CountRows(SqliteConnection db)
    {
        var tables = new List<string>();
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%';";
            using var reader = command.ExecuteReader();
            while (reader.Read()) tables.Add(reader.GetString(0));
        }

        var total = 0L;
        foreach (var table in tables)
        {
            total += ScalarLong(db, $"SELECT count(*) FROM \"{table.Replace("\"", "\"\"", StringComparison.Ordinal)}\";");
        }

        return total;
    }

    internal static string? Meta(SqliteConnection db, string key)
    {
        if (!TableExists(db, BusinessStore.MetaTable)) return null;
        using var command = db.CreateCommand();
        command.CommandText = "SELECT value FROM business_meta WHERE key=$key;";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar()?.ToString();
    }

    internal static void SetMeta(SqliteConnection db, SqliteTransaction? tx, string key, string value)
    {
        using var command = db.CreateCommand();
        command.CommandText =
            "INSERT INTO business_meta(key,value) VALUES($key,$value) " +
            "ON CONFLICT(key) DO UPDATE SET value=excluded.value;";
        command.Transaction = tx;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// WAL 归位。<c>wal_checkpoint(TRUNCATE)</c> 返回三列 <c>(busy, log, checkpointed)</c>：
    /// <c>busy=1</c> 表示还有别的连接挡着，WAL 没被咽进主库——此时做快照会漏掉最近提交，必须中止。
    /// </summary>
    internal static int Checkpoint(SqliteConnection db, bool truncate)
    {
        using var command = db.CreateCommand();
        command.CommandText = truncate ? "PRAGMA wal_checkpoint(TRUNCATE);" : "PRAGMA wal_checkpoint(FULL);";
        using var reader = command.ExecuteReader();
        return reader.Read() ? Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture) : 1;
    }
}
