using System.Diagnostics;
using XingYuan.Core.Visual;
using XingYuan.VisualPatch;

/// <summary>
/// 3-5 基准（<c>--p3-bench=p3-5</c>）：10 轮「双根交错 + 同根双服」应用/恢复。
/// <para>
/// 判据不是「跑得快」，而是**零串档**：
/// 1. 两服区字节数完全相同（都是 65536 字节），只靠长度根本分不出串没串，所以每个判据都比字节；
/// 2. 两个产品根各自装自己那一服，不能互相写对方的服区文件，内容也不能互换；
/// 3. 同一个产品根上先后装两个服区，两份覆盖文件必须各自保持自己的内容；
/// 4. 意图只有一份（<c>PatchJournal</c> 记的是最后一次应用）：先恢复后装的那个可以成功，
///    再恢复先装的那个必须被**具名拒绝**且文件一个字节不动——这里断言的是「不假装恢复成功」。
/// </para>
/// <para>
/// 全程只用 <c>%TEMP%</c> 下的临时根，finally 里删干净，不碰用户正式的 <c>%LOCALAPPDATA%\XingYuan</c>。
/// </para>
/// </summary>
internal static class VisualPatchBench
{
    private const int Rounds = 10;

    internal static int Run()
    {
        var stamp = Guid.NewGuid().ToString("N")[..8];
        var rootA = Path.Combine(Path.GetTempPath(), $"xingyuan-vpbench-{stamp}-a");
        var rootB = Path.Combine(Path.GetTempPath(), $"xingyuan-vpbench-{stamp}-b");
        var applierA = new PatchApplier(rootA);
        var applierB = new PatchApplier(rootB);

        var asia = PaletteCatalog.BuiltInBaseline("asia");
        var europe = PaletteCatalog.BuiltInBaseline("europe");
        var asiaInA = PatchPaths.Target(rootA, "asia");
        var europeInA = PatchPaths.Target(rootA, "europe");
        var europeInB = PatchPaths.Target(rootB, "europe");

        var applied = 0;
        var restored = 0;
        var dualRegion = 0;
        var refused = 0;
        var crossed = 0;
        var failed = 0;

        Console.WriteLine($"== P3 A 批 · 视觉补丁基准（p3-5）：{Rounds} 轮双服交错 ==");
        var watch = Stopwatch.StartNew();
        try
        {
            for (var round = 0; round < Rounds; round++)
            {
                // 1) 根 A 装 asia、根 B 装 europe（同一轮内交错，制造「同时存在两份补丁」的机会）。
                if (applierA.Apply("asia", asia).Ok && SameBytes(asiaInA, asia)) applied++;
                else failed++;
                if (applierB.Apply("europe", europe).Ok && SameBytes(europeInB, europe)) applied++;
                else failed++;

                // 2) 串档判据：根 A 不能冒出 europe，根 B 不能冒出 asia，内容也不能互换。
                if (File.Exists(europeInA)
                    || File.Exists(PatchPaths.Target(rootB, "asia"))
                    || SameBytes(asiaInA, europe)
                    || SameBytes(europeInB, asia))
                {
                    crossed++;
                }

                // 3) 同一产品根上再装 europe：两份文件的字节必须各归各的。
                if (applierA.Apply("europe", europe).Ok && SameBytes(asiaInA, asia) && SameBytes(europeInA, europe)) dualRegion++;
                else failed++;

                // 4) 意图只有一份（最后一次是 europe）：先恢复 europe 成功，再恢复 asia 必须被具名拒绝。
                if (applierA.Restore("europe").Ok && !File.Exists(europeInA)) restored++;
                else failed++;

                var restoreAsia = applierA.Restore("asia");
                if (!restoreAsia.Ok && !string.IsNullOrEmpty(restoreAsia.Reason) && SameBytes(asiaInA, asia)) refused++;
                else failed++;

                // 5) 根 B 恢复自己那一服。
                if (applierB.Restore("europe").Ok && !File.Exists(europeInB)) restored++;
                else failed++;

                // 清场：被拒绝的那份覆盖文件由基准自己删，下一轮从「原件」开始，轮次之间不互相污染。
                DeleteQuietly(asiaInA);
            }
        }
        finally
        {
            watch.Stop();
            DeleteQuietly(rootA);
            DeleteQuietly(rootB);
        }

        Console.WriteLine($"轮数={Rounds} 应用成功={applied} 恢复成功={restored} 同根双服={dualRegion} "
                          + $"单意图拒绝={refused} 串档={crossed} 失败={failed} 用时 {watch.ElapsedMilliseconds} ms");

        if (crossed != 0 || failed != 0)
        {
            Console.WriteLine("P3 BENCH FAILED");
            return 1;
        }

        Console.WriteLine("P3 BENCH ALL PASSED");
        return 0;
    }

    private static bool SameBytes(string path, byte[] expected)
        => File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(expected);

    /// <summary>删临时文件/目录：失败只留一行，不把基准判成失败（删不掉是环境问题，不是补丁逻辑错）。</summary>
    private static void DeleteQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            else if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"  warn 未删除（{path}）：{ex.Message}");
        }
    }
}
