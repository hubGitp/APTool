using System.Diagnostics;
using XingYuan.VisualPatch;

/// <summary>
/// P3 单组测试入口：<c>--suite=&lt;组&gt;</c> / <c>--p3-bench=&lt;组&gt;</c>。
/// <para>
/// 没有这两个参数时返回 <c>null</c>，<see cref="Program"/> 继续走原来的全量断言 + 23 场景，
/// 老行为一个字节都不变。与 <c>--pipe</c>/<c>--scenario=</c>/<c>--eval-scenes</c>/<c>--bench-scenes</c>
/// 混传视为用法错误：那种组合到底想跑哪一半没人说得清，直接退出码 2 让人改命令行。
/// </para>
/// 退出码：0 全过 / 1 断言失败 / 2 参数错误或未知组 / 3 已登记但未实现。
/// </summary>
internal static class P3Suites
{
    /// <summary>业务库存储组件（A 批第 1 件）。</summary>
    private const string Storage = "p3-storage";

    /// <summary>多账号与后台观察（3-6）。</summary>
    private const string Accounts = "p3-6";

    /// <summary>抽卡导入与统计（3-4）。</summary>
    private const string Gacha = "p3-4";

    /// <summary>独立视觉补丁（3-5）。</summary>
    private const string VisualPatch = "p3-5";

    /// <summary>已实现的组（按跑全量时的顺序）。</summary>
    private static readonly (string Group, string Title)[] Implemented =
    {
        (Storage, "共享业务库存储组件"),
        (Accounts, "多账号与后台观察"),
        (Gacha, "抽卡导入与统计"),
        (VisualPatch, "独立视觉补丁"),
    };

    /// <summary>已登记但还没接入的专项组（组名、模块号、中文名）。</summary>
    private static readonly (string Group, string Module, string Title)[] Registered =
    {
        ("p3-1", "3-1", "家园订单与生产"),
        ("p3-2", "3-2", "家园例行任务"),
        ("p3-3", "3-3", "副本与体力"),
        ("p3-7", "3-7", "声明式工坊"),
        ("p3-8", "3-8", "局域网抄机与历史记录"),
    };

    /// <summary>与单组入口互斥的既有开关。</summary>
    private static readonly string[] Exclusive = { "--pipe", "--eval-scenes", "--bench-scenes", "--scenario=" };

    /// <summary>返回 <c>null</c> 表示「本轮不是单组跑」，调用方继续走全量路径。</summary>
    internal static int? TryRun(string[] args)
    {
        var suite = ValueOf(args, "--suite=");
        var bench = ValueOf(args, "--p3-bench=");
        if (suite is null && bench is null) return null;

        var conflict = args.FirstOrDefault(a => Exclusive.Contains(a) || a.StartsWith("--scenario=", StringComparison.Ordinal));
        if (conflict is not null)
        {
            Console.WriteLine($"用法错误：{conflict} 不能与 --suite/--p3-bench 混用（一次只跑一种）。");
            return 2;
        }

        if (suite is not null && bench is not null)
        {
            Console.WriteLine("用法错误：--suite 与 --p3-bench 一次只能给一个。");
            return 2;
        }

        return suite is not null ? RunSuite(suite) : RunBench(bench!);
    }

    private static int RunSuite(string suite)
    {
        if (string.Equals(suite, "all", StringComparison.OrdinalIgnoreCase))
        {
            return RunAllSuites();
        }

        if (string.Equals(suite, Storage, StringComparison.OrdinalIgnoreCase)) return RunStorage();
        if (string.Equals(suite, Accounts, StringComparison.OrdinalIgnoreCase)) return RunAccounts();
        if (string.Equals(suite, Gacha, StringComparison.OrdinalIgnoreCase)) return RunGacha();
        if (string.Equals(suite, VisualPatch, StringComparison.OrdinalIgnoreCase)) return RunVisualPatch();

        var known = Registered.FirstOrDefault(r => string.Equals(r.Group, suite, StringComparison.OrdinalIgnoreCase));
        if (known.Group is not null)
        {
            Console.WriteLine($"未实现：{known.Module} 专项尚未接入（{known.Title}，组 {known.Group} 已登记）。");
            return 3;
        }

        Console.WriteLine($"未知的测试组：{suite}");
        PrintAvailable();
        return 2;
    }

    private static int RunBench(string bench)
    {
        if (string.Equals(bench, "all", StringComparison.OrdinalIgnoreCase))
        {
            var storageExit = BusinessStoreBench.Run();
            var accountsExit = AccountBench.Run();
            var visualExit = VisualPatchBench.Run();
            var gachaExit = GachaBench.Run();
            return storageExit == 0 && accountsExit == 0 && visualExit == 0 && gachaExit == 0 ? 0 : 1;
        }

        if (string.Equals(bench, Storage, StringComparison.OrdinalIgnoreCase)) return BusinessStoreBench.Run();
        if (string.Equals(bench, Accounts, StringComparison.OrdinalIgnoreCase)) return AccountBench.Run();
        if (string.Equals(bench, VisualPatch, StringComparison.OrdinalIgnoreCase)) return VisualPatchBench.Run();
        if (string.Equals(bench, Gacha, StringComparison.OrdinalIgnoreCase)) return GachaBench.Run();
        Console.WriteLine($"可用：{string.Join("、", Implemented.Select(i => i.Group))}、all");
        return 2;
    }

    /// <summary>p3-storage：共享业务库存储组件门禁。</summary>
    private static int RunStorage() => RunGroup(Storage, "共享业务库存储组件", BusinessStoreAssertions.Run);

    /// <summary>p3-6：多账号与后台观察门禁。</summary>
    private static int RunAccounts() => RunGroup(Accounts, "多账号与后台观察", AccountAssertions.Run);

    /// <summary>p3-4：抽卡导入与统计（解析 + 历史库 + 暂存提交 + OCR 降级）门禁。</summary>
    private static int RunGacha() => RunGroup(Gacha, "抽卡导入与统计", GachaStoreAssertions.Run);

    /// <summary>p3-5：独立视觉补丁（色板校验 + 应用/恢复状态机）门禁。</summary>
    private static int RunVisualPatch() => RunGroup(VisualPatch, "独立视觉补丁", VisualPatchAssertions.Run);

    /// <summary>跑所有已实现的组：任一失败即失败退出，跑完所有组（不早退，一次看全）。</summary>
    private static int RunAllSuites()
    {
        var exits = new[] { RunStorage(), RunAccounts(), RunGacha(), RunVisualPatch() };
        return exits.All(code => code == 0) ? 0 : 1;
    }

    /// <summary>
    /// 单组门禁的公共壳：统计、限时提醒、退出码。
    /// <para>
    /// 断言失败只打印失败项，通过数只在末尾汇总；用例自己炸了也必须算失败，
    /// 否则「异常」会被读成「0 失败」——所以 catch 里显式计一次失败并把堆栈打全。
    /// </para>
    /// </summary>
    private static int RunGroup(string group, string title, Action<Action<bool, string>> body)
    {
        Console.WriteLine($"== P3 A 批 · {title}（{group}） ==");
        var total = 0;
        var failures = 0;
        var watch = Stopwatch.StartNew();

        void Check(bool condition, string name)
        {
            total++;
            if (condition) return;
            failures++;
            Console.WriteLine($"  FAIL {name}");
        }

        try
        {
            body(Check);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failures++;
            Console.WriteLine($"  FAIL 套件异常：{ex}");
        }

        watch.Stop();
        var passed = Math.Max(0, total - failures);
        Console.WriteLine($"{group}：{passed}/{total} 断言通过，用时 {watch.ElapsedMilliseconds} ms");
        if (watch.Elapsed > TimeSpan.FromSeconds(30))
        {
            Console.WriteLine("  warn 单组门禁超过 30 秒（总纲 §三 要求 30 秒内跑完）");
        }

        if (failures > 0)
        {
            Console.WriteLine("P3 SUITE FAILED");
            return 1;
        }

        Console.WriteLine("P3 SUITE ALL PASSED");
        return 0;
    }

    private static void PrintAvailable()
    {
        Console.WriteLine($"可用测试组：{string.Join("、", Implemented.Select(i => i.Group))}（已实现）、all，以及已登记未实现的 "
                          + string.Join("、", Registered.Select(r => r.Group)) + "。");
    }

    /// <summary>取 <c>--x=value</c> 的值；也接受 <c>--x value</c> 这种分开写的命令行。</summary>
    private static string? ValueOf(string[] args, string prefix)
    {
        var inline = args.FirstOrDefault(a => a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        if (inline is not null) return inline[prefix.Length..].Trim();

        var index = Array.FindIndex(args, a => string.Equals(a, prefix.TrimEnd('='), StringComparison.OrdinalIgnoreCase));
        if (index < 0 || index + 1 >= args.Length) return null;
        var value = args[index + 1].Trim();
        return value.StartsWith("--", StringComparison.Ordinal) ? null : value;
    }
}
