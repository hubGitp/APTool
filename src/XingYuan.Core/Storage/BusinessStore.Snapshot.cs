using Microsoft.Data.Sqlite;

namespace XingYuan.Core.Storage;

/// <summary>
/// 快照的额外校验（行数、模块自己的不变量）。返回 <c>null</c> 表示通过，返回字符串就是失败原因。
/// 组件不猜模块的 schema，只负责「把校验器摆在正确的位置上」。
/// </summary>
public interface ISnapshotValidator
{
    /// <param name="snapshotPath">已经复制好、即将被采用的那份副本。</param>
    string? Validate(string snapshotPath);
}

/// <summary>一致快照的产物。</summary>
public sealed record BusinessSnapshot(string Path, long Bytes, string Sha256);

/// <summary>
/// 一致快照：先把自己这边的 WAL 全部咽进主库，再复制主库文件。
/// <para>
/// 顺序不能反：直接复制 <c>.db</c> 会漏掉还躺在 <c>-wal</c> 里的「最近一次已提交事务」——
/// 3-4 的抽卡导入与迁移都建立在这条前提上（快照里必须有最近一次提交）。
/// </para>
/// </summary>
public sealed partial class BusinessStore
{
    /// <summary>
    /// 生成一致快照到 <paramref name="destination"/>（覆盖同名文件）。
    /// 失败一律抛 <see cref="BusinessStoreException"/>：<c>snapshot-busy</c> / <c>snapshot-copy-failed</c> /
    /// <c>snapshot-verify-failed:&lt;原因&gt;</c>，并且**不留下半截副本**。
    /// </summary>
    public BusinessSnapshot CreateSnapshot(string destination, ISnapshotValidator? validator = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            int busy;
            try
            {
                busy = BusinessStoreSql.Checkpoint(_db, truncate: true);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 5)
            {
                busy = 1;
            }

            if (busy != 0)
            {
                // 源库一个字节都不动：不复制、不截断、不重试到超时。
                throw new BusinessStoreException(
                    "snapshot-busy",
                    $"业务库 {DatabasePath} 被其它连接占用，WAL 未归位，快照已中止（不会产生半截副本）");
            }

            var full = Path.GetFullPath(destination);
            var directory = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            try
            {
                File.Copy(DatabasePath, full, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDelete(full);
                throw new BusinessStoreException("snapshot-copy-failed", $"复制业务库失败：{ex.Message}", ex);
            }

            var reason = VerifyCopy(full, validator);
            if (reason is not null)
            {
                TryDelete(full);
                throw new BusinessStoreException(
                    $"snapshot-verify-failed:{reason}", $"快照校验未通过（{reason}），副本已删除：{full}");
            }

            var bytes = new FileInfo(full).Length;
            _log?.Info($"business store: 快照完成 {DatabasePath} -> {full}（{bytes} 字节）");
            return new BusinessSnapshot(full, bytes, BusinessStoreHashing.Sha256(full));
        }
    }

    /// <summary>副本自检：先 SQLite 自己的 <c>quick_check</c>，再交给调用方的校验器。</summary>
    private static string? VerifyCopy(string path, ISnapshotValidator? validator)
    {
        try
        {
            using (var db = BusinessStoreSql.OpenRaw(path))
            {
                var check = BusinessStoreSql.Scalar(db, "PRAGMA quick_check;");
                if (!string.Equals(check, "ok", StringComparison.OrdinalIgnoreCase)) return $"quick-check:{check}";
            }
        }
        catch (SqliteException ex)
        {
            return $"quick-check:{ex.SqliteErrorCode}";
        }

        // 校验用的连接会把 -wal/-shm 建在副本旁边；它们是校验过程的副作用，不能留在副本上。
        BusinessStoreFiles.DeleteSidecars(path);
        return validator?.Validate(path);
    }

    /// <summary>尽力删掉副本。删不掉必须留日志：残留的半个副本会被下一次迁移误判成「目标已脏」。</summary>
    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            BusinessStoreFiles.DeleteSidecars(path, _log);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Warn($"business store: 快照副本清理失败（{path}）：{ex.Message}");
        }
    }
}
