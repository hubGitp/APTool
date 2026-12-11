using System.Security.Cryptography;

namespace XingYuan.Core.Updates;

/// <summary>一个文件在这次更新里要做什么。</summary>
public enum UpdateAction
{
    /// <summary>本地哈希与清单一致：一个字节都不动。</summary>
    Skip,

    /// <summary>本地有但哈希不一致：覆盖。</summary>
    Replace,

    /// <summary>本地没有：新增。</summary>
    Add,
}

/// <summary>计划里的一行：这个文件要跳过、覆盖还是新增。</summary>
public sealed record UpdatePlanItem(string Path, UpdateAction Action, string? LocalSha256, string NewSha256);

/// <summary>
/// 增量计划：只列清单里点过名的文件，本地多出来的文件不动也不删
/// （更新只负责「把清单上的文件弄成清单说的样子」，不负责清理）。
/// </summary>
public sealed class UpdatePlan
{
    internal UpdatePlan(IReadOnlyList<UpdatePlanItem> items)
    {
        Items = items;
        foreach (var item in items)
        {
            switch (item.Action)
            {
                case UpdateAction.Skip:
                    SkipCount++;
                    break;
                case UpdateAction.Replace:
                    ReplaceCount++;
                    break;
                case UpdateAction.Add:
                    AddCount++;
                    break;
            }
        }
    }

    /// <summary>计划明细，顺序与清单一致。</summary>
    public IReadOnlyList<UpdatePlanItem> Items { get; }

    /// <summary>跳过的文件数（哈希一致）。</summary>
    public int SkipCount { get; }

    /// <summary>要覆盖的文件数。</summary>
    public int ReplaceCount { get; }

    /// <summary>要新增的文件数。</summary>
    public int AddCount { get; }

    /// <summary>要动的文件数（覆盖 + 新增）。</summary>
    public int PendingCount => ReplaceCount + AddCount;

    /// <summary>一个文件都不用动。</summary>
    public bool IsCurrent => PendingCount == 0;
}

/// <summary>一次覆盖的结果（成功才可能有备份目录）。</summary>
public sealed record UpdateResult(bool Ok, int Written, int Skipped, string? BackupDir, string Message);

/// <summary>
/// 更新落盘器：算增量、先备份再覆盖、失败整批回滚、覆盖后复核哈希。
///
/// 这里只做本机文件搬运，不碰网络——下载由调用方把文件预置到「暂存目录」再叫这里，
/// 这样覆盖逻辑可以离线断言，也能保证「校验不过就一个文件都不覆盖」。
/// </summary>
public static class UpdateApplier
{
    /// <summary>文件 sha256（小写十六进制）；读不了返回空串。</summary>
    public static string TryHashFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try
        {
            if (!File.Exists(path)) return string.Empty;
            using var stream = File.OpenRead(path);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    /// <summary>按清单比对本地文件，算出这次要动哪些。目标目录不存在时全部算新增。</summary>
    public static UpdatePlan BuildPlan(UpdateManifest manifest, string targetDir)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var items = new List<UpdatePlanItem>(manifest.Files.Count);
        foreach (var file in manifest.Files)
        {
            var localPath = ToLocalPath(targetDir, file.Path);
            var localSha = TryHashFile(localPath);
            var action = localSha.Length == 0
                ? UpdateAction.Add
                : string.Equals(localSha, file.Sha256, StringComparison.OrdinalIgnoreCase)
                    ? UpdateAction.Skip
                    : UpdateAction.Replace;
            items.Add(new UpdatePlanItem(file.Path, action, localSha.Length == 0 ? null : localSha, file.Sha256));
        }

        return new UpdatePlan(items);
    }
    /// <summary>
    /// 这次真正要从更新来源取的文件：本地哈希已经与清单一致的那些不取。
    /// 增量包按这个列表打包（只带变化的文件），App 也按这个列表暂存，
    /// 两边口径必须一致——否则「只带变化文件」的包会被当成缺文件而拒绝。
    /// </summary>
    public static IReadOnlyList<UpdateFile> PendingFiles(UpdateManifest manifest, string targetDir)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var pending = new List<UpdateFile>(manifest.Files.Count);
        foreach (var file in manifest.Files)
        {
            var local = TryHashFile(ToLocalPath(targetDir, file.Path));
            if (local.Length == 0 || !string.Equals(local, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                pending.Add(file);
            }
        }

        return pending;
    }


    /// <summary>
    /// 覆盖：先整批校验暂存目录里的文件，全部对得上才开始动目标目录；
    /// 动之前逐个备份到 <c>backupRoot/&lt;yyyyMMdd-HHmmss&gt;/</c>，
    /// 任何一个失败（含覆盖后复核不通过）就按备份逆序还原并返回中文原因。
    /// </summary>
    public static bool TryApply(
        UpdateManifest manifest,
        string targetDir,
        string stagingDir,
        string backupRoot,
        out UpdateResult? result,
        out string reason)
    {
        result = null;
        reason = string.Empty;
        ArgumentNullException.ThrowIfNull(manifest);

        if (string.IsNullOrWhiteSpace(targetDir))
        {
            reason = "没有指定要更新的目录";
            return false;
        }

        if (string.IsNullOrWhiteSpace(stagingDir) || !Directory.Exists(stagingDir))
        {
            reason = "暂存目录不存在，请先下载更新包";
            return false;
        }

        var plan = BuildPlan(manifest, targetDir);
        var pending = plan.Items.Where(item => item.Action != UpdateAction.Skip).ToList();
        if (pending.Count == 0)
        {
            result = new UpdateResult(true, 0, plan.SkipCount, null, "已是最新版本");
            return true;
        }

        // 第一关：暂存目录里的文件必须与清单完全一致，否则一个字节都不写。
        foreach (var item in pending)
        {
            var staged = ToLocalPath(stagingDir, item.Path);
            if (!File.Exists(staged))
            {
                reason = $"更新包里缺少 {item.Path}";
                return false;
            }

            var expected = manifest.Find(item.Path);
            if (expected is not null)
            {
                var length = new FileInfo(staged).Length;
                if (length != expected.Size)
                {
                    reason = $"{item.Path} 的大小与清单不符（清单 {expected.Size} 字节，实际 {length} 字节）";
                    return false;
                }
            }

            var stagedSha = TryHashFile(staged);
            if (!string.Equals(stagedSha, item.NewSha256, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"{item.Path} 的校验值不对，更新包可能损坏";
                return false;
            }
        }

        var backupDir = CreateBackupDir(backupRoot);
        var journal = new List<(string Path, bool HadOriginal, string BackupPath)>();
        var written = 0;

        foreach (var item in pending)
        {
            var target = ToLocalPath(targetDir, item.Path);
            try
            {
                var folder = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

                var hadOriginal = File.Exists(target);
                var backup = string.Empty;
                if (hadOriginal)
                {
                    backup = ToLocalPath(backupDir, item.Path);
                    var backupFolder = Path.GetDirectoryName(backup);
                    if (!string.IsNullOrEmpty(backupFolder)) Directory.CreateDirectory(backupFolder);
                    File.Copy(target, backup, true);
                }

                journal.Add((target, hadOriginal, backup));
                File.Copy(ToLocalPath(stagingDir, item.Path), target, true);
                written++;

                var after = TryHashFile(target);
                if (!string.Equals(after, item.NewSha256, StringComparison.OrdinalIgnoreCase))
                {
                    var restored = Rollback(journal);
                    reason = $"{item.Path} 覆盖后复核不通过，已回滚 {restored} 个文件";
                    return false;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var restored = Rollback(journal);
                reason = $"覆盖 {item.Path} 失败：{ex.Message}；已回滚 {restored} 个文件";
                return false;
            }
        }

        var message = plan.AddCount == 0
            ? $"已更新 {written} 个文件（跳过 {plan.SkipCount} 个未变化），备份在 {backupDir}"
            : $"已更新 {written} 个文件（其中新增 {plan.AddCount} 个，跳过 {plan.SkipCount} 个未变化），备份在 {backupDir}";
        result = new UpdateResult(true, written, plan.SkipCount, backupDir, message);
        return true;
    }

    /// <summary>复核：清单上每个文件在本地都必须存在且哈希一致。更新完与更新前都能用。</summary>
    public static bool TryVerify(UpdateManifest manifest, string targetDir, out string reason)
    {
        reason = string.Empty;
        ArgumentNullException.ThrowIfNull(manifest);
        foreach (var file in manifest.Files)
        {
            var local = ToLocalPath(targetDir, file.Path);
            if (!File.Exists(local))
            {
                reason = $"缺少文件：{file.Path}";
                return false;
            }

            if (!string.Equals(TryHashFile(local), file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"文件与清单不一致：{file.Path}";
                return false;
            }
        }

        return true;
    }

    /// <summary>清单里的相对路径（用 <c>/</c>）落到某个目录下的本地路径。</summary>
    public static string ToLocalPath(string root, string relativePath)
    {
        var parts = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        foreach (var part in parts)
        {
            current = Path.Combine(current, part);
        }

        return current;
    }

    private static string CreateBackupDir(string backupRoot)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var candidate = Path.Combine(backupRoot, stamp);
        var index = 2;
        while (Directory.Exists(candidate))
        {
            candidate = Path.Combine(backupRoot, $"{stamp}-{index}");
            index++;
        }

        Directory.CreateDirectory(candidate);
        return candidate;
    }

    /// <summary>按日志逆序还原：有备份的拷回去，本次新增的删掉。返回还原的文件数。</summary>
    private static int Rollback(List<(string Path, bool HadOriginal, string BackupPath)> journal)
    {
        var restored = 0;
        for (var i = journal.Count - 1; i >= 0; i--)
        {
            var entry = journal[i];
            try
            {
                if (entry.HadOriginal && File.Exists(entry.BackupPath))
                {
                    File.Copy(entry.BackupPath, entry.Path, true);
                    restored++;
                }
                else if (!entry.HadOriginal && File.Exists(entry.Path))
                {
                    File.Delete(entry.Path);
                    restored++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 回滚也失败时不再二次抛：调用方拿到的是「尽量还原」的结果，日志里另有记录。
            }
        }

        return restored;
    }
}
