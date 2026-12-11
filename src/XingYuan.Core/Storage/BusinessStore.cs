using System.Globalization;
using Microsoft.Data.Sqlite;
using XingYuan.Core.Hosting;
using XingYuan.Core.Logging;

namespace XingYuan.Core.Storage;

/// <summary>
/// 业务库种类（P3 总纲 §二）。每种一块库文件，schema 与迁移由各自模块负责；
/// 这里只约定文件名，避免 3-1/3-3/3-4/3-8 各起一套目录。
/// </summary>
public static class BusinessStoreKinds
{
    /// <summary>3-1 家园订单与生产。</summary>
    public const string Home = "home";

    /// <summary>3-3 副本与体力。</summary>
    public const string Domain = "domain";

    /// <summary>3-4 抽卡导入与统计。</summary>
    public const string Gacha = "gacha";

    /// <summary>3-8 局域网抄机与历史记录。</summary>
    public const string History = "history";

    public static IReadOnlyList<string> All { get; } = new[] { Home, Domain, Gacha, History };

    public static bool IsKnown(string? kind) => kind is Home or Domain or Gacha or History;
}

public enum BusinessStoreMode
{
    ReadWrite,
    ReadOnly,
}

/// <summary>业务库的具名失败。原因码进状态与日志，调用方不做字符串猜测。</summary>
public sealed class BusinessStoreException(string reason, string message, Exception? inner = null)
    : Exception(message, inner)
{
    /// <summary>具名原因，见 <c>docs/说明-P3-业务库存储组件.md</c> 的失败名表。</summary>
    public string Reason { get; } = reason;
}

/// <summary>
/// 打开业务库的结果。<see cref="Refusal"/> 非空时 <see cref="Store"/> 一定为 <c>null</c>：
/// 组件绝不“打不开就新建一个”，那样会把用户的库悄悄覆盖掉。
/// </summary>
public sealed record BusinessStoreOpenResult(
    BusinessStore? Store,
    bool ReadOnly,
    bool NeedsMigration,
    string? Degraded,
    string? Refusal)
{
    public bool Ok => Store is not null;

    internal static BusinessStoreOpenResult Refused(string reason, bool readOnly = false, string? degraded = null)
        => new(null, readOnly, false, degraded, reason);
}

/// <summary>
/// 业务库（抽卡、家园、副本、历史记录）的共享打开入口。三件事在这里收口：
/// <list type="number">
/// <item>打开即做 <c>quick_check</c>：坏了就报 <c>business-db-corrupt</c>，改名留证的做法留给运行台账，业务库这里只拒绝；</item>
/// <item>版本门禁：库比程序新 → 只读兼容；库比程序旧 → 拒写并要求迁移；</item>
/// <item>第一次业务提交落 <c>write_commits</c>：迁移前可回滚、迁移后已提交就冻结的依据。</item>
/// </list>
/// 写入方只有 Worker：进程内用同一把门闩串行化连接，跨进程用 <see cref="BusinessStoreLatch"/>。
/// </summary>
public sealed partial class BusinessStore : IDisposable
{
    /// <summary>当前程序支持的 schema 版本。</summary>
    public const int SchemaVersion = 1;

    internal const string MetaTable = "business_meta";
    internal const string CommitsKey = "write_commits";

    private readonly object _gate = new();
    private readonly SqliteConnection _db;
    private readonly AgentLog? _log;
    private bool _disposed;

    private BusinessStore(
        SqliteConnection db,
        AccountScope scope,
        string kind,
        string databasePath,
        bool readOnly,
        bool needsMigration,
        string? degraded,
        string? readOnlyReason,
        string? schemaOlderReason,
        string? frozenReason,
        AgentLog? log)
    {
        _db = db;
        _log = log;
        Scope = scope;
        Kind = kind;
        DatabasePath = databasePath;
        ReadOnly = readOnly;
        NeedsMigration = needsMigration;
        Degraded = degraded;
        ReadOnlyReason = readOnlyReason;
        SchemaOlderReason = schemaOlderReason;
        FrozenReason = frozenReason;
    }

    public AccountScope Scope { get; }

    public string Kind { get; }

    public string DatabasePath { get; }

    /// <summary>本进程不允许写（冻结标记、更高版本的库、或调用方要求只读）。</summary>
    public bool ReadOnly { get; }

    /// <summary>库比程序旧，必须用 <see cref="BusinessStoreMigrator"/> 升级后才能写。</summary>
    public bool NeedsMigration { get; }

    /// <summary>降级/受限的具名原因（正常为空）。</summary>
    public string? Degraded { get; }

    /// <summary>冻结标记里的原因（正常为空）。</summary>
    public string? FrozenReason { get; }

    private string? ReadOnlyReason { get; }

    private string? SchemaOlderReason { get; }

    /// <summary>已提交的业务写入次数；迁移前必须为 0 才能原地替换。</summary>
    public long WriteCommits
    {
        get
        {
            lock (_gate)
            {
                return BusinessStoreSql.ParseLong(BusinessStoreSql.Meta(_db, CommitsKey));
            }
        }
    }

    /// <summary>
    /// 打开（或首次创建）某个作用域的业务库。
    /// </summary>
    public static BusinessStoreOpenResult Open(
        AccountScope scope,
        string kind,
        AgentLog? log = null,
        BusinessStoreMode mode = BusinessStoreMode.ReadWrite)
    {
        if (!BusinessStoreKinds.IsKnown(kind)) return BusinessStoreOpenResult.Refused($"business-kind-unknown:{kind}");

        string databasePath;
        try
        {
            databasePath = AccountPaths.DatabasePath(scope, kind);
        }
        catch (AccountScopeException ex)
        {
            return BusinessStoreOpenResult.Refused(ex.Reason);
        }

        var frozen = BusinessStoreFrozen.Read(databasePath);
        var readOnly = mode == BusinessStoreMode.ReadOnly || frozen is not null;
        if (readOnly && !File.Exists(databasePath))
        {
            return BusinessStoreOpenResult.Refused("business-db-missing", readOnly: true, degraded: frozen?.Degraded);
        }

        SqliteConnection? db = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
            db = new SqliteConnection(ConnectionString(databasePath));
            db.Open();
            BusinessStoreSql.Exec(db, "PRAGMA busy_timeout=3000;");
            BusinessStoreSql.Exec(db, "PRAGMA journal_mode=WAL;");
            if (!readOnly) BusinessStoreSql.Exec(db, "PRAGMA synchronous=NORMAL;");

            var check = BusinessStoreSql.Scalar(db, "PRAGMA quick_check;");
            if (!string.Equals(check, "ok", StringComparison.OrdinalIgnoreCase))
            {
                db.Dispose();
                db = null;
                log?.Warn($"business store: quick_check 未通过（{check}）：{databasePath}，保留原库不重建");
                return BusinessStoreOpenResult.Refused("business-db-corrupt");
            }

            var hasMeta = BusinessStoreSql.TableExists(db, MetaTable);
            var userTables = BusinessStoreSql.CountUserTables(db);
            int? schema = hasMeta ? ParseInt(BusinessStoreSql.Meta(db, "schema_version")) : null;

            if (!hasMeta)
            {
                if (userTables > 0 || readOnly)
                {
                    db.Dispose();
                    db = null;
                    log?.Warn($"business store: {databasePath} 不是业务库（无 {MetaTable}），拒绝接管");
                    return BusinessStoreOpenResult.Refused(readOnly ? "business-db-missing" : "business-db-foreign");
                }
            }
            else if (schema is null && userTables > 1)
            {
                db.Dispose();
                db = null;
                log?.Warn($"business store: {databasePath} 缺少 schema_version，拒绝接管");
                return BusinessStoreOpenResult.Refused("business-schema-missing");
            }

            string? degraded = frozen?.Degraded;
            string? schemaOlder = null;
            var needsMigration = false;
            if (schema is { } version && version > SchemaVersion)
            {
                readOnly = true;
                degraded ??= $"business-schema-newer:{version.ToString(CultureInfo.InvariantCulture)}";
            }
            else if (schema is { } older && older < SchemaVersion)
            {
                needsMigration = true;
                schemaOlder = $"business-schema-older:{older.ToString(CultureInfo.InvariantCulture)}";
                degraded ??= schemaOlder;
            }
            else if (schema is null)
            {
                if (readOnly)
                {
                    db.Dispose();
                    db = null;
                    return BusinessStoreOpenResult.Refused("business-schema-missing", readOnly: true, degraded: frozen?.Degraded);
                }

                // 新库：一次把门面建齐。写版本号要用事务，避免“表建了一半、版本没落”被当成旧库。
                BusinessStoreSql.Exec(db, BusinessStoreSql.MetaSchema);
                using var tx = db.BeginTransaction();
                BusinessStoreSql.SetMeta(db, tx, "schema_version", SchemaVersion.ToString(CultureInfo.InvariantCulture));
                BusinessStoreSql.SetMeta(db, tx, "created_at", DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
                BusinessStoreSql.SetMeta(db, tx, "kind", kind);
                tx.Commit();
                schema = SchemaVersion;
            }

            var readOnlyReason = frozen is not null
                ? frozen.Degraded
                : readOnly ? degraded : null;

            var store = new BusinessStore(
                db, scope, kind, databasePath, readOnly, needsMigration, degraded,
                readOnlyReason, schemaOlder, frozen?.Reason, log);
            db = null;
            log?.Info(
                $"business store: 打开 {kind} schema={schema?.ToString(CultureInfo.InvariantCulture) ?? "-"} " +
                $"readonly={(readOnly ? "yes" : "no")} needs-migration={(needsMigration ? "yes" : "no")} " +
                $"path={databasePath}");
            return new BusinessStoreOpenResult(store, readOnly, needsMigration, degraded, null);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            db?.Dispose();
            var reason = Classify(ex);
            log?.Warn($"business store: 打开失败（{reason}）：{ex.Message}");
            return BusinessStoreOpenResult.Refused(reason, readOnly);
        }
    }

    /// <summary>开一次业务写入：一个事务一次提交，提交时累加 <c>write_commits</c>。</summary>
    public BusinessWrite BeginWrite() => BeginWriteCore(allowSchemaWrite: false);

    /// <summary>读：与写入共用同一把进程内门闩，避免「边写边读」看到半个事务。</summary>
    public T Read<T>(Func<SqliteConnection, T> read)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return read(_db);
        }
    }

    public string? Meta(string key) => Read(db => BusinessStoreSql.Meta(db, key));

    /// <summary>本库的业务行数（所有用户表求和）。迁移与诊断用。</summary>
    public long CountRows() => Read(BusinessStoreSql.CountRows);

    public void SetMeta(string key, string value)
    {
        using var write = BeginWrite();
        BusinessStoreSql.SetMeta(write.Connection, write.Transaction, key, value);
        write.Commit();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            // 关连接的同时让 WAL 归位：留下 -wal 会被下一次 File.Replace 判成“库还在用”。
            _db.Dispose();
        }
    }

    internal BusinessWrite BeginWriteCore(bool allowSchemaWrite)
    {
        if (ReadOnly)
        {
            throw new BusinessStoreException(
                ReadOnlyReason ?? "business-store-readonly", $"业务库只读，不能写入：{DatabasePath}");
        }

        if (NeedsMigration && !allowSchemaWrite)
        {
            throw new BusinessStoreException(
                SchemaOlderReason ?? "business-schema-older", $"业务库需要迁移后才能写入：{DatabasePath}");
        }

        Monitor.Enter(_gate);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return new BusinessWrite(this, _db, _db.BeginTransaction());
        }
        catch
        {
            Monitor.Exit(_gate);
            throw;
        }
    }

    internal void CommitWrite(BusinessWrite write)
    {
        try
        {
            BusinessStoreSql.ExecOn(
                write.Connection, write.Transaction,
                "INSERT INTO business_meta(key,value) VALUES('write_commits','1') " +
                "ON CONFLICT(key) DO UPDATE SET value=CAST(CAST(value AS INTEGER)+1 AS TEXT);");
            write.Transaction.Commit();
        }
        finally
        {
            write.Transaction.Dispose();
            Monitor.Exit(_gate);
        }
    }

    internal void RollbackWrite(BusinessWrite write)
    {
        try
        {
            try
            {
                write.Transaction.Rollback();
            }
            catch (SqliteException ex)
            {
                _log?.Warn($"business store: 回滚失败（连接可能已断）：{ex.Message}");
            }
        }
        finally
        {
            write.Transaction.Dispose();
            Monitor.Exit(_gate);
        }
    }

    private static string ConnectionString(string databasePath) => new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Private,
        Pooling = false,
        DefaultTimeout = 5,
    }.ToString();

    private static int? ParseInt(string? text)
        => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static bool IsStorageFailure(Exception ex)
        => ex is SqliteException or IOException or UnauthorizedAccessException
            or DllNotFoundException or BadImageFormatException or TypeInitializationException;

    private static string Classify(Exception ex) => ex switch
    {
        // 11 = SQLITE_CORRUPT，26 = SQLITE_NOTADB：这两种才叫库坏了。
        SqliteException { SqliteErrorCode: 11 or 26 } => "business-db-corrupt",
        DllNotFoundException or BadImageFormatException => "business-native-missing",
        TypeInitializationException { InnerException: DllNotFoundException or BadImageFormatException } => "business-native-missing",
        _ => "business-store-unavailable",
    };
}

/// <summary>一次业务写入。忘记提交即回滚（<see cref="Dispose"/> 兜底），不会把半个事务留成事实。</summary>
public sealed class BusinessWrite : IDisposable
{
    private BusinessStore? _owner;

    internal BusinessWrite(BusinessStore owner, SqliteConnection connection, SqliteTransaction transaction)
    {
        _owner = owner;
        Connection = connection;
        Transaction = transaction;
    }

    public SqliteConnection Connection { get; }

    public SqliteTransaction Transaction { get; }

    public void Commit()
    {
        var owner = _owner ?? throw new InvalidOperationException("写入已经结束，不能重复提交");
        _owner = null;
        owner.CommitWrite(this);
    }

    public void Rollback()
    {
        var owner = _owner;
        if (owner is null) return;
        _owner = null;
        owner.RollbackWrite(this);
    }

    public void Dispose() => Rollback();
}
