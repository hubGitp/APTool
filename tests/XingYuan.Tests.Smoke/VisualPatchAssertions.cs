using System.Text;
using XingYuan.Core.Visual;
using XingYuan.VisualPatch;

/// <summary>
/// 3-5「独立视觉补丁」门禁：色板校验（Core 里唯一那一套）+ 应用/恢复状态机。
/// <para>
/// 全部跑在 <c>%TEMP%</c> 下的两份临时产品根里（<c>-a</c> / <c>-b</c>），不碰
/// <c>%LOCALAPPDATA%\XingYuan</c> 的真实数据；两份根同时用是为了验证“双服交错互不影响”。
/// 断言文件自己建目录、自己在 finally 里删，不依赖任何夹具（尤其不依赖 BusinessStoreFixtures）。
/// </para>
/// </summary>
internal static class VisualPatchAssertions
{
    /// <summary>跑完所有断言。<paramref name="check"/> 由调用方提供（单组入口只统计，全量入口逐条打印）。</summary>
    internal static void Run(Action<bool, string> check)
    {
        ArgumentNullException.ThrowIfNull(check);

        var stamp = Guid.NewGuid().ToString("N")[..8];
        var rootA = Path.Combine(Path.GetTempPath(), $"xingyuan-visualpatch-{stamp}-a");
        var rootB = Path.Combine(Path.GetTempPath(), $"xingyuan-visualpatch-{stamp}-b");
        var applierA = new PatchApplier(rootA);
        var applierB = new PatchApplier(rootB);
        var asia = PaletteCatalog.BuiltInBaseline("asia");
        var europe = PaletteCatalog.BuiltInBaseline("europe");

        try
        {
            // ── 路径解析：默认根与显式根 ──────────────────────────────────────────────
            check(PatchPaths.Resolve(null).EndsWith("XingYuan", StringComparison.Ordinal),
                "默认产品根是 %LOCALAPPDATA%\\XingYuan");
            check(string.Equals(PatchPaths.Resolve(rootA), rootA, StringComparison.OrdinalIgnoreCase),
                "显式产品根按参数解析");
            check(applierA.Root.Length > 0, "应用器持有已展开的产品根");

            // ── A. 首次安装：目标原本不存在 ──────────────────────────────────────────
            check(applierA.Inspect("asia") == PatchState.Original, "首装前状态为原件");
            var install = applierA.Apply("asia", asia);
            var targetA = PatchPaths.Target(rootA, "asia");
            check(install.Ok && install.Reason == PatchApplier.ReasonOk, "首装应用成功且原因具名");
            check(install.BackupPath is null, "首装没有原件需要备份");
            check(File.Exists(targetA) && File.ReadAllBytes(targetA).AsSpan().SequenceEqual(asia),
                "首装后目标字节与色板逐字节一致");
            check(applierA.Inspect("asia") == PatchState.Applied, "首装后状态为已应用");
            check(PaletteCatalog.Load(targetA, "asia").Ok, "写出的覆盖文件能被同一套校验读出");
            check(File.Exists(PatchPaths.JournalFile(rootA)), "应用后意图文件已落盘");
            check(File.Exists(PatchPaths.ReceiptFile(rootA)), "应用后回执已落盘");

            // ── B. 重复应用：幂等，且不产生第二份备份 ────────────────────────────────
            var backupCountBefore = CountFiles(PatchPaths.BackupDir(rootA));
            var again = applierA.Apply("asia", asia);
            check(again.Ok && again.Reason == PatchApplier.ReasonOk, "重复应用仍然成功");
            check(CountFiles(PatchPaths.BackupDir(rootA)) == backupCountBefore, "重复应用不产生第二份备份");
            check(File.ReadAllBytes(targetA).AsSpan().SequenceEqual(asia), "重复应用后字节不变");

            // ── C. 恢复两次：第一次删掉覆盖文件，第二次必须仍是具名结果且不改文件 ────
            var restore1 = applierA.Restore("asia");
            check(restore1.Ok && restore1.Reason == PatchApplier.ReasonOk, "原先没有文件时恢复成功");
            check(!File.Exists(targetA), "恢复后覆盖文件已删除");
            check(applierA.Inspect("asia") == PatchState.Original, "恢复后状态回到原件");

            var restore2 = applierA.Restore("asia");
            check(restore2.Reason is PatchApplier.ReasonOk or PatchApplier.ReasonDrift,
                $"第二次恢复是具名结果（{restore2.Reason}）");
            check(!File.Exists(targetA), "第二次恢复不改文件（仍然没有覆盖文件）");

            // ── D. 原件存在：应用再恢复，逐字节 + SHA-256 双条件 ─────────────────────
            var targetB = PatchPaths.Target(rootB, "europe");
            var original = MakeOriginalBytes("europe");
            var originalSha = PaletteCatalog.Sha256(original);
            Directory.CreateDirectory(Path.GetDirectoryName(targetB) ?? rootB);
            File.WriteAllBytes(targetB, original);
            check(applierB.Inspect("europe") == PatchState.Original, "原件不是色板时也算原件状态");

            var withOriginal = applierB.Apply("europe", europe);
            check(withOriginal.Ok, "原件存在时应用成功");
            check(withOriginal.BackupPath is not null && File.Exists(withOriginal.BackupPath),
                "原件已存进 _backup");
            var backupPath = PatchPaths.Backup(rootB, "europe");
            check(string.Equals(PaletteCatalog.Sha256(File.ReadAllBytes(backupPath)), originalSha, StringComparison.Ordinal),
                "备份哈希等于原件哈希");
            check(File.ReadAllBytes(targetB).AsSpan().SequenceEqual(europe), "应用后目标等于补丁字节");
            check(applierB.Inspect("europe") == PatchState.Applied, "应用后状态为已应用");

            var restoreB = applierB.Restore("europe");
            var restored = File.ReadAllBytes(targetB);
            check(restoreB.Ok, "原件存在时恢复成功");
            check(restored.AsSpan().SequenceEqual(original), "恢复后逐字节等于原件");
            check(string.Equals(PaletteCatalog.Sha256(restored), originalSha, StringComparison.Ordinal),
                "恢复后 SHA-256 等于原件");
            check(applierB.Inspect("europe") == PatchState.Original, "恢复后状态回到原件");

            // ── E. 双服交错：两份根各自装自己的服区，互不影响 ────────────────────────
            var crossA = applierA.Apply("asia", asia);
            var crossB = applierB.Apply("europe", europe);
            check(crossA.Ok && crossB.Ok, "两份根同时应用成功");
            check(applierA.Inspect("asia") == PatchState.Applied && applierB.Inspect("europe") == PatchState.Applied,
                "两份根各自处于已应用");
            check(applierA.Inspect("europe") == PatchState.Original, "根 a 上的 europe 仍是原件");
            check(!File.Exists(PatchPaths.Target(rootA, "europe")), "根 a 下没有 europe 的覆盖文件");
            check(File.ReadAllBytes(PatchPaths.Target(rootA, "asia")).AsSpan().SequenceEqual(asia),
                "根 a 的 asia 字节未被根 b 影响");
            check(File.ReadAllBytes(targetB).AsSpan().SequenceEqual(europe), "根 b 的 europe 字节正确");

            // 把根 b 还原成原件，后面「被占用」「备份损坏」都从这里出发。
            check(applierB.Restore("europe").Ok, "交错后根 b 能正常恢复");

            // ── F. 目标被独占打开 ────────────────────────────────────────────────────
            var beforeLock = File.ReadAllBytes(targetB);
            PatchResult locked;
            using (var hold = new FileStream(targetB, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                locked = applierB.Apply("europe", europe);
            }

            check(!locked.Ok && locked.Reason == PatchApplier.ReasonLocked,
                $"目标被占用时返回 visual-patch-locked（{locked.Reason}）");
            check(File.ReadAllBytes(targetB).AsSpan().SequenceEqual(beforeLock), "被占用时目标一个字节都没改");

            // ── G. 备份损坏：判定还原不一致，并且不动目标 ────────────────────────────
            check(applierB.Apply("europe", europe).Ok, "构造备份损坏前先应用成功");
            var corrupted = File.ReadAllBytes(backupPath);
            corrupted[0] ^= 0xFF;
            File.WriteAllBytes(backupPath, corrupted);
            var mismatch = applierB.Restore("europe");
            check(!mismatch.Ok && mismatch.Reason == PatchApplier.ReasonRestoreMismatch,
                $"备份被改坏时返回 visual-patch-restore-mismatch（{mismatch.Reason}）");
            check(File.ReadAllBytes(targetB).AsSpan().SequenceEqual(europe), "备份损坏时保留证据、不动目标");

            File.WriteAllBytes(backupPath, original);
            var repaired = applierB.Restore("europe");
            check(repaired.Ok && File.ReadAllBytes(targetB).AsSpan().SequenceEqual(original),
                "备份修复后能逐字节还原原件");

            // ── E2. 同一个产品根上先后装两个服区：前一个的覆盖文件不能被后一个顶掉 ────
            var sameRoot = applierA.Apply("europe", europe);
            check(sameRoot.Ok, "同一产品根上再装第二个服区成功");
            check(applierA.Inspect("asia") == PatchState.Applied,
                "装上第二个服区后第一个服区仍显示已应用（意图只剩最后一次，靠内置基线认出来）");
            check(File.ReadAllBytes(PatchPaths.Target(rootA, "asia")).AsSpan().SequenceEqual(asia),
                "第一个服区的覆盖文件没被第二个服区动过");
            var crossRestore = applierA.Restore("asia");
            check(crossRestore.Reason is PatchApplier.ReasonDrift or PatchApplier.ReasonOk,
                $"同根双服区时恢复第一个服区是具名结果（{crossRestore.Reason}）");
            check(File.ReadAllBytes(PatchPaths.Target(rootA, "asia")).AsSpan().SequenceEqual(asia),
                "拿不到本服区意图时保留现场、不动文件");
            // ── H. 色板校验：长度 / 版本 / 区域 ──────────────────────────────────────
            var loadDir = Path.Combine(rootA, "load");
            Directory.CreateDirectory(loadDir);

            var shortPath = Path.Combine(loadDir, "short.bin");
            File.WriteAllBytes(shortPath, new byte[PaletteCatalog.ByteLength - 4]);
            check(PaletteCatalog.Load(shortPath, "asia").Reason == "palette-size-mismatch",
                "长度不符 → palette-size-mismatch");

            var versionPath = WritePalette(loadDir, "v2.bin", "asia", version: 2);
            check(PaletteCatalog.Load(versionPath, "asia").Reason == "palette-version-unknown",
                "版本不认识 → palette-version-unknown");

            var asiaPath = WritePalette(loadDir, "asia.bin", "asia", version: PaletteCatalog.Version);
            check(PaletteCatalog.Load(asiaPath, "europe").Reason == "palette-region-mismatch",
                "区域不符 → palette-region-mismatch");

            var okLoad = PaletteCatalog.Load(asiaPath, "asia");
            check(okLoad.Ok && okLoad.Reason == "ok" && okLoad.Bytes is not null,
                "同区域色板校验通过");
            check(string.Equals(okLoad.Sha256, PaletteCatalog.Sha256(asia), StringComparison.Ordinal),
                "校验结果的哈希与基线一致");
            check(PaletteCatalog.Load(Path.Combine(loadDir, "nope.bin"), "asia").Reason == "palette-missing",
                "文件不存在 → palette-missing");
            check(PaletteCatalog.Load(loadDir, "asia").Reason == "palette-not-file",
                "目录 → palette-not-file");
            check(PaletteCatalog.Load(null, "asia").Reason == "palette-missing", "空路径 → palette-missing");
            check(PaletteCatalog.BuiltInBaseline("asia").AsSpan().SequenceEqual(asia),
                "同一区域两次生成字节一致");
            check(!PaletteCatalog.BuiltInBaseline("asia").AsSpan().SequenceEqual(PaletteCatalog.BuiltInBaseline("europe")),
                "不同区域生成不同色板");
            check(PaletteCatalog.BuiltInBaseline("asia").Length == PaletteCatalog.ByteLength,
                "基线色板长度等于 ByteLength");

            // ── I. 目标指向根外（服区 id 里带 ..\..）─────────────────────────────────
            var escapeName = $"xingyuan-visualpatch-{stamp}-evil";
            var escaped = applierA.Apply(Path.Combine("..", "..", escapeName), asia);
            check(!escaped.Ok && escaped.Reason == PatchApplier.ReasonOutsideRoot,
                $"越界服区 → visual-patch-outside-root（{escaped.Reason}）");
            check(!Directory.Exists(Path.Combine(Path.GetTempPath(), escapeName)),
                "越界时没有在产品根外创建任何目录");
            check(applierA.Restore(Path.Combine("..", "..", escapeName)).Reason == PatchApplier.ReasonOutsideRoot,
                "越界服区的恢复同样被拒");

            // ── J. 故障注入：四个阶段各崩一次，状态必须可解释 ────────────────────────
            var stages = new[]
            {
                PatchApplier.StageAfterIntent,
                PatchApplier.StageAfterBackup,
                PatchApplier.StageBeforeReplace,
                PatchApplier.StageBeforeReceipt,
            };

            var stageIndex = 0;
            foreach (var stage in stages)
            {
                stageIndex++;
                var region = $"stage{stageIndex}";
                var stagePalette = PaletteCatalog.BuiltInBaseline(region);
                var stageTarget = PatchPaths.Target(rootA, region);
                var hasOriginal = stage is PatchApplier.StageBeforeReplace or PatchApplier.StageBeforeReceipt;
                var stageOriginal = hasOriginal ? MakeOriginalBytes(region) : null;

                if (stageOriginal is not null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(stageTarget) ?? rootA);
                    File.WriteAllBytes(stageTarget, stageOriginal);
                }

                PatchResult crashed;
                PatchApplier.FaultInjector = name =>
                {
                    if (string.Equals(name, stage, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException($"fault:{name}");
                    }
                };

                try
                {
                    crashed = applierA.Apply(region, stagePalette);
                }
                finally
                {
                    PatchApplier.FaultInjector = null;
                }

                check(!crashed.Ok, $"{stage}：注入故障后返回失败");
                check(crashed.Reason == PatchApplier.ReasonIoFailed,
                    $"{stage}：模拟崩溃映射为 visual-patch-io-failed（{crashed.Reason}）");
                check(!File.Exists(PatchPaths.Staging(rootA, region)), $"{stage}：暂存载荷已清理");

                if (stageOriginal is null)
                {
                    check(!File.Exists(stageTarget), $"{stage}：回落到没有覆盖文件");
                }
                else
                {
                    check(File.ReadAllBytes(stageTarget).AsSpan().SequenceEqual(stageOriginal),
                        $"{stage}：回落到原字节");
                }

                var journal = PatchJournal.TryRead(PatchPaths.JournalFile(rootA));
                check(journal.Ok && journal.Intent?.Stage.StartsWith(PatchStages.FailedPrefix, StringComparison.Ordinal) == true,
                    $"{stage}：意图里记下 Failed:<原因>（{journal.Intent?.Stage}）");
            }

            // ── K. 意图文件被写坏：恢复必须 fail-closed ─────────────────────────────
            File.WriteAllText(PatchPaths.JournalFile(rootA), "{ 半截 json");
            var brokenJournal = applierA.Restore("asia");
            check(!brokenJournal.Ok && brokenJournal.Reason == PatchApplier.ReasonJournalInvalid,
                $"意图读坏 → visual-patch-journal-invalid（{brokenJournal.Reason}）");
            check(PatchJournal.TryRead(PatchPaths.JournalFile(rootA)).Reason == PatchJournal.Unreadable,
                "读坏的意图给出具名原因 journal-unreadable");
        }
        finally
        {
            PatchApplier.FaultInjector = null;
            DeleteDirectory(rootA);
            DeleteDirectory(rootB);
        }
    }

    /// <summary>用内置基线造一份色板文件，只改版本号：专供“版本不认识”这条断言。</summary>
    private static string WritePalette(string dir, string name, string region, int version)
    {
        var bytes = PaletteCatalog.BuiltInBaseline(region);
        BitConverter.GetBytes(version).CopyTo(bytes, PaletteCatalog.VersionOffset);
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>造一份“用户原本的痕迹”：长度刻意不等于色板，哈希也绝不等于任何基线。</summary>
    private static byte[] MakeOriginalBytes(string region)
    {
        var seed = Encoding.UTF8.GetBytes(region);
        var bytes = new byte[PaletteCatalog.ByteLength + 13];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)((i * 37 + seed[i % seed.Length] + 11) & 0xFF);
        }

        return bytes;
    }

    /// <summary>数目录里的文件；目录不存在算 0（首装时 <c>_backup</c> 还不存在）。</summary>
    private static int CountFiles(string dir) => Directory.Exists(dir) ? Directory.GetFiles(dir).Length : 0;

    /// <summary>删临时根；删不掉不影响结论（临时目录由系统回收）。</summary>
    private static void DeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 有句柄没释放时删不掉：断言已经跑完，留一份临时目录比让整套门禁变红更有用。
            return;
        }
    }
}
