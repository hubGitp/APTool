using System.IO;
using System.Security.Cryptography;
using XingYuan.Core.Visual;

namespace XingYuan.VisualPatch;

/// <summary>目标文件相对“原件 / 已应用 / 漂移”的三态。</summary>
public enum PatchState
{
    /// <summary>没有覆盖文件（或目标与原件逐字节一致）。</summary>
    Original,

    /// <summary>目标就是本工具应用过的补丁。</summary>
    Applied,

    /// <summary>目标哈希既不是已知补丁哈希也不是原件哈希：被别的东西改过。</summary>
    Drift,
}

/// <summary>一次应用/恢复的结果；失败必带具名原因。</summary>
/// <param name="Ok">是否成功。</param>
/// <param name="Reason">具名原因（成功为 <c>visual-patch-ok</c>）。</param>
/// <param name="BackupPath">原件备份路径；原来没有文件时为 <c>null</c>。</param>
public sealed record PatchResult(bool Ok, string Reason, string? BackupPath)
{
    /// <summary>成功结果。</summary>
    internal static PatchResult Success(string reason, string? backupPath = null) => new(true, reason, backupPath);

    /// <summary>失败结果。</summary>
    internal static PatchResult Fail(string reason) => new(false, reason, null);
}

/// <summary>
/// 应用/恢复状态机：意图先落盘 → 原件进备份 → 载荷进暂存并刷盘 → 原子发布 → 回执。
/// <para>
/// 任何一步失败都立刻回落到内置基线状态（本次创建的覆盖文件删掉、原文件按备份还原），
/// 并返回具名原因；绝不出现“半份补丁 + 不知道原来是什么”的残局。
/// </para>
/// <para>
/// 恢复是 fail-closed 的：现文件哈希既不是本补丁也不是原件时判定漂移 <c>visual-patch-drift</c>，
/// 保留证据、不动文件——用户手上的东西可能比我们的备份更新。
/// </para>
/// </summary>
public sealed class PatchApplier
{
    /// <summary>成功。</summary>
    public const string ReasonOk = "visual-patch-ok";
    /// <summary>目标文件被占用（共享冲突）。</summary>
    public const string ReasonLocked = "visual-patch-locked";
    /// <summary>磁盘满。</summary>
    public const string ReasonDiskFull = "visual-patch-disk-full";
    /// <summary>目标不在允许根内（服区 id 带 <c>..\..</c> 之类的越界值）。</summary>
    public const string ReasonOutsideRoot = "visual-patch-outside-root";
    /// <summary>目标被别的东西改过：既不是本补丁也不是原件。</summary>
    public const string ReasonDrift = "visual-patch-drift";
    /// <summary>应存在原件备份却找不到。</summary>
    public const string ReasonBackupMissing = "visual-patch-backup-missing";
    /// <summary>还原后的字节与记录的原件哈希不一致。</summary>
    public const string ReasonRestoreMismatch = "visual-patch-restore-mismatch";
    /// <summary>意图文件缺失或读坏：没有“原来是什么”的记录，拒绝动手。</summary>
    public const string ReasonJournalInvalid = "visual-patch-journal-invalid";
    /// <summary>其它 IO 失败（读写权限、路径异常、被中间件干扰等）。</summary>
    public const string ReasonIoFailed = "visual-patch-io-failed";
    /// <summary>故障注入阶段：意图写完之后。</summary>
    public const string StageAfterIntent = "after-intent";
    /// <summary>故障注入阶段：原件备份完之后。</summary>
    public const string StageAfterBackup = "after-backup";
    /// <summary>故障注入阶段：原子发布之前。</summary>
    public const string StageBeforeReplace = "before-replace";
    /// <summary>故障注入阶段：写回执之前。</summary>
    public const string StageBeforeReceipt = "before-receipt";

    /// <summary>
    /// 仅供测试的故障注入点：在这些阶段名之后调用一次，抛异常即模拟“正好崩在这里”。
    /// 默认为 <c>null</c>，发布构建里不产生任何效果。
    /// </summary>
    public static Action<string>? FaultInjector { get; set; }

    private readonly string _root;

    /// <summary>用产品根构造；<paramref name="productRoot"/> 为空时用默认根 <c>%LOCALAPPDATA%\XingYuan</c>。</summary>
    public PatchApplier(string? productRoot) => _root = PatchPaths.Resolve(productRoot);

    /// <summary>本实例使用的产品根（已展开成绝对路径）。</summary>
    public string Root => _root;

    /// <summary>应用补丁：幂等（目标已是本补丁时成功且不再备份），失败必有具名原因。</summary>
    public PatchResult Apply(string region, byte[] palette)
    {
        if (palette is null || palette.Length != PaletteCatalog.ByteLength)
        {
            return PatchResult.Fail("palette-size-mismatch");
        }

        var target = PatchPaths.Target(_root, region);
        if (!PatchPaths.IsInsideRoot(PatchPaths.VisualDir(_root), target)) return PatchResult.Fail(ReasonOutsideRoot);

        var patchSha = PaletteCatalog.Sha256(palette);
        var journalFile = PatchPaths.JournalFile(_root);
        var backupPath = PatchPaths.Backup(_root, region);
        var stagingPath = PatchPaths.Staging(_root, region);

        // 幂等：目标已经是本补丁 → 不备份、不发布、不写第二份备份。
        if (string.Equals(HashFile(target), patchSha, StringComparison.OrdinalIgnoreCase))
        {
            if (!File.Exists(journalFile)) return PatchResult.Success(ReasonOk);
            var known = PatchJournal.TryRead(journalFile);
            if (!known.Ok || known.Intent is null) return PatchResult.Fail(ReasonJournalInvalid);
            return PatchResult.Success(ReasonOk, known.Intent.BackupPath);
        }

        // 被占用时先拦下：此时写意图/备份都是白做，还会留下“有意图没结果”的噪声。
        if (Probe(target) is { } probeReason) return PatchResult.Fail(probeReason);

        var originalExisted = File.Exists(target);
        var originalSha = originalExisted ? HashFile(target) : null;
        if (originalExisted && originalSha is null) return PatchResult.Fail(ReasonIoFailed);

        var intent = new PatchIntent
        {
            Region = region ?? string.Empty,
            TargetPath = target,
            OriginalExisted = originalExisted,
            OriginalSha256 = originalSha,
            BackupPath = originalExisted ? backupPath : null,
            PatchSha256 = patchSha,
            StartedAt = DateTimeOffset.Now,
            Stage = PatchStages.Pending,
        };

        if (!PatchJournal.Write(journalFile, intent).Ok) return PatchResult.Fail(ReasonIoFailed);

        try
        {
            Inject(StageAfterIntent);

            // 顺序是硬的：先备份原件，再写载荷。反过来一旦载荷写坏，原件已经没了。
            if (originalExisted)
            {
                Directory.CreateDirectory(PatchPaths.BackupDir(_root));
                WriteDurable(backupPath, File.ReadAllBytes(target));
                if (!string.Equals(HashFile(backupPath), originalSha, StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException("backup-verify-failed");
                }

                intent = intent with { Stage = PatchStages.BackedUp };
                if (!PatchJournal.Write(journalFile, intent).Ok) throw new IOException("journal-write-failed");
            }

            Inject(StageAfterBackup);

            Directory.CreateDirectory(PatchPaths.StagingDir(_root));
            WriteDurable(stagingPath, palette);
            intent = intent with { Stage = PatchStages.Staged };
            if (!PatchJournal.Write(journalFile, intent).Ok) throw new IOException("journal-write-failed");

            Inject(StageBeforeReplace);

            Publish(stagingPath, target);

            if (!string.Equals(HashFile(target), patchSha, StringComparison.OrdinalIgnoreCase))
            {
                return Rollback(target, intent, originalExisted, backupPath, originalSha, stagingPath, ReasonIoFailed);
            }

            intent = intent with { Stage = PatchStages.Published };
            if (!PatchJournal.Write(journalFile, intent).Ok) throw new IOException("journal-write-failed");

            Inject(StageBeforeReceipt);

            // 回执只是给人看的一行结论；写不进去不影响“补丁已经生效”这个事实。
            PatchJournal.WriteReceipt(PatchPaths.ReceiptFile(_root), new PatchReceipt
            {
                Region = intent.Region,
                TargetPath = target,
                PatchSha256 = patchSha,
                OriginalSha256 = originalSha,
                Stage = PatchStages.Published,
                Ok = true,
                At = DateTimeOffset.Now,
            });

            return PatchResult.Success(ReasonOk, intent.BackupPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // InvalidOperationException 是故障注入用的“模拟崩溃”，其余是真实 IO 失败。
            return Rollback(target, intent, originalExisted, backupPath, originalSha, stagingPath, MapIo(ex));
        }
    }

    /// <summary>恢复：现文件必须是本补丁才动手；原先有文件就逐字节还原并复核哈希。</summary>
    public PatchResult Restore(string region)
    {
        var target = PatchPaths.Target(_root, region);
        if (!PatchPaths.IsInsideRoot(PatchPaths.VisualDir(_root), target)) return PatchResult.Fail(ReasonOutsideRoot);

        var journalFile = PatchPaths.JournalFile(_root);
        var journal = PatchJournal.TryRead(journalFile);

        // 没有意图就不知道“原来是什么”，一律拒绝：瞎还原等于拿备份赌用户的文件。
        if (!journal.Ok || journal.Intent is null) return PatchResult.Fail(ReasonJournalInvalid);
        var intent = journal.Intent;
        if (!string.Equals(intent.Region, region ?? string.Empty, StringComparison.Ordinal))
        {
            // 意图属于另一个服区（单份意图只留最后一次）：本服区只能做“能确定安全”的那一半，
            // 没有覆盖文件就当已恢复，有文件则判定漂移、一个字节都不动。
            return File.Exists(target) ? PatchResult.Fail(ReasonDrift) : PatchResult.Success(ReasonOk);
        }

        if (Probe(target) is { } probeReason) return PatchResult.Fail(probeReason);

        try
        {
            var current = HashFile(target);

            if (!intent.OriginalExisted)
            {
                // 原先没有文件：只删本工具创建且哈希一致的覆盖文件。
                if (current is null) return FinishRestore(intent, ReasonOk);
                if (!string.Equals(current, intent.PatchSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return Fail(intent, ReasonDrift, target);
                }

                File.Delete(target);
                return FinishRestore(intent, ReasonOk);
            }

            var backupFile = intent.BackupPath;
            if (backupFile is null || !File.Exists(backupFile))
            {
                return Fail(intent, ReasonBackupMissing, target);
            }

            if (!string.Equals(HashFile(backupFile), intent.OriginalSha256, StringComparison.OrdinalIgnoreCase))
            {
                // 备份本身坏了：判定为还原不一致，保留现场（目标一个字节都不动）。
                return Fail(intent, ReasonRestoreMismatch, target);
            }

            if (current is not null && string.Equals(current, intent.OriginalSha256, StringComparison.OrdinalIgnoreCase))
            {
                // 第二次恢复：已经是原件，具名成功且不改文件。
                return FinishRestore(intent, ReasonOk);
            }

            if (current is not null && !string.Equals(current, intent.PatchSha256, StringComparison.OrdinalIgnoreCase))
            {
                return Fail(intent, ReasonDrift, target);
            }

            var original = File.ReadAllBytes(backupFile);
            WriteDurable(target, original);

            var restored = File.ReadAllBytes(target);
            if (!restored.AsSpan().SequenceEqual(original)
                || !string.Equals(PaletteCatalog.Sha256(restored), intent.OriginalSha256, StringComparison.OrdinalIgnoreCase))
            {
                return Fail(intent, ReasonRestoreMismatch, target);
            }

            return FinishRestore(intent, ReasonOk);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Fail(intent, MapIo(ex), target);
        }
    }

    /// <summary>
    /// 看当前状态：与本补丁一致为已应用，与原件一致（或本工具从没动过）为原件，其余为漂移。
    /// <para>
    /// 意图文件只保留最后一次操作，所以“本服区没有意图”不等于“被人改过”：这时改用内置基线的哈希
    /// 当已知补丁哈希——它确定性生成，不需要外部文件，也不会把用户自己的文件误判成漂移。
    /// </para>
    /// </summary>
    public PatchState Inspect(string region)
    {
        var target = PatchPaths.Target(_root, region);
        if (!PatchPaths.IsInsideRoot(PatchPaths.VisualDir(_root), target)) return PatchState.Drift;
        var regionId = region ?? string.Empty;

        var journalFile = PatchPaths.JournalFile(_root);
        var current = HashFile(target);

        // 连意图文件都没有：本工具从没在这台机器上动过补丁，目标就是原件。
        if (!File.Exists(journalFile)) return PatchState.Original;

        var journal = PatchJournal.TryRead(journalFile);
        // 有意图却读不懂：现在说什么都不可信，按漂移处理（不动文件，交给人看）。
        if (!journal.Ok || journal.Intent is null) return PatchState.Drift;

        var mine = journal.Intent;
        var forThisRegion = string.Equals(mine.Region, regionId, StringComparison.Ordinal);
        if (current is null) return PatchState.Original;

        var patchSha = forThisRegion ? mine.PatchSha256 : PaletteCatalog.Sha256(PaletteCatalog.BuiltInBaseline(regionId));
        if (string.Equals(current, patchSha, StringComparison.OrdinalIgnoreCase)) return PatchState.Applied;
        if (forThisRegion && string.Equals(current, mine.OriginalSha256, StringComparison.OrdinalIgnoreCase)) return PatchState.Original;

        // 本服区没有意图、文件又不是内置基线：可能是别人放的文件，也可能是上一次装的其它色板。不动它。
        return PatchState.Drift;
    }

    /// <summary>回落到内置基线状态：本次创建的覆盖文件删掉，原文件按备份逐字节还原。</summary>
    private PatchResult Rollback(
        string target,
        PatchIntent intent,
        bool originalExisted,
        string backupPath,
        string? originalSha,
        string stagingPath,
        string reason)
    {
        var restored = RestoreForRollback(target, originalExisted, backupPath, originalSha);
        TryDelete(stagingPath);

        var failed = intent with { Stage = PatchStages.Failed(reason) };
        PatchJournal.Write(PatchPaths.JournalFile(_root), failed);

        PatchJournal.WriteReceipt(PatchPaths.ReceiptFile(_root), new PatchReceipt
        {
            Region = intent.Region,
            TargetPath = target,
            PatchSha256 = intent.PatchSha256,
            OriginalSha256 = originalSha,
            Stage = failed.Stage,
            Ok = false,
            At = DateTimeOffset.Now,
        });

        // 回落自己失败时，原因前面加一个后缀：这样“补丁没装上”和“原件也没保住”在日志里分得开。
        return PatchResult.Fail(restored ? reason : ReasonIoFailed + "+rollback-failed");
    }

    /// <summary>回落用的还原：原件在就按备份写回并复核，原来没有就把本次创建的文件删掉。</summary>
    private static bool RestoreForRollback(string target, bool originalExisted, string backupPath, string? originalSha)
    {
        try
        {
            if (originalExisted)
            {
                if (originalSha is null || !File.Exists(backupPath)) return false;
                var bytes = File.ReadAllBytes(backupPath);
                if (!string.Equals(PaletteCatalog.Sha256(bytes), originalSha, StringComparison.OrdinalIgnoreCase)) return false;
                WriteDurable(target, bytes);
                return string.Equals(HashFile(target), originalSha, StringComparison.OrdinalIgnoreCase);
            }

            if (File.Exists(target)) File.Delete(target);
            return !File.Exists(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>写 Restored 阶段 + 成功回执。</summary>
    private PatchResult FinishRestore(PatchIntent intent, string reason)
    {
        PatchJournal.Write(PatchPaths.JournalFile(_root), intent with { Stage = PatchStages.Restored });
        PatchJournal.WriteReceipt(PatchPaths.ReceiptFile(_root), new PatchReceipt
        {
            Region = intent.Region,
            TargetPath = intent.TargetPath,
            PatchSha256 = intent.PatchSha256,
            OriginalSha256 = intent.OriginalSha256,
            Stage = PatchStages.Restored,
            Ok = true,
            At = DateTimeOffset.Now,
        });

        return PatchResult.Success(reason, intent.BackupPath);
    }

    /// <summary>失败收尾：记 Failed 阶段 + 失败回执（都不影响返回的原因）。</summary>
    private PatchResult Fail(PatchIntent intent, string reason, string target)
    {
        PatchJournal.Write(PatchPaths.JournalFile(_root), intent with { Stage = PatchStages.Failed(reason) });
        PatchJournal.WriteReceipt(PatchPaths.ReceiptFile(_root), new PatchReceipt
        {
            Region = intent.Region,
            TargetPath = target,
            PatchSha256 = intent.PatchSha256,
            OriginalSha256 = intent.OriginalSha256,
            Stage = PatchStages.Failed(reason),
            Ok = false,
            At = DateTimeOffset.Now,
        });

        return PatchResult.Fail(reason);
    }

    /// <summary>故障注入：抛出的异常会被 Apply 的 catch 变成具名失败并触发回落。</summary>
    private static void Inject(string stage) => FaultInjector?.Invoke(stage);

    /// <summary>原子发布：同卷替换；目标不存在时用 Move（不存在“替换失败但目标已删”的窗口）。</summary>
    private static void Publish(string stagingPath, string target)
    {
        var folder = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

        if (File.Exists(target))
        {
            File.Replace(stagingPath, target, destinationBackupFileName: null, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(stagingPath, target);
        }
    }

    /// <summary>写一个字节数组并真正刷盘：断电后“文件在但内容不全”是最难查的一类事故。</summary>
    private static void WriteDurable(string path, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    /// <summary>文件 SHA-256（小写十六进制）；不存在或读不了返回 <c>null</c>。</summary>
    private static string? HashFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>探一下目标能不能独占打开：被别的进程独占持有就是“被占用”。</summary>
    private static string? Probe(string path)
    {
        if (!File.Exists(path)) return null;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return null;
        }
        catch (IOException ex)
        {
            return MapIo(ex);
        }
        catch (UnauthorizedAccessException)
        {
            // 只读属性/权限不足：不是“占用”，但同样不能改。
            return ReasonIoFailed;
        }
    }

    /// <summary>把 IO 异常映射成具名原因：占用、磁盘满、其它。</summary>
    private static string MapIo(Exception ex)
    {
        if (ex is not IOException io) return ReasonIoFailed;

        var code = io.HResult & 0xFFFF;
        if (code is 32 or 33) return ReasonLocked;      // ERROR_SHARING_VIOLATION / LOCK_VIOLATION
        if (code is 39 or 112) return ReasonDiskFull;   // ERROR_HANDLE_DISK_FULL / ERROR_DISK_FULL
        return ReasonIoFailed;
    }

    /// <summary>删临时文件；删不掉不影响结论（它是 <c>.bin</c> 暂存，不参与任何判定）。</summary>
    private static void TryDelete(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
    }
}
