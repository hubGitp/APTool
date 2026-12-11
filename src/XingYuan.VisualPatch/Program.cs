using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using XingYuan.Core.Visual;

namespace XingYuan.VisualPatch;

/// <summary>
/// 入口：不带参数就开界面；带 <c>--apply/--restore/--status &lt;region&gt;</c> 就走无人值守，
/// 结果打到标准输出、退出码 0 成功 / 1 失败（自测与批处理只认这一条）。
/// <para>
/// 另外接受 <c>--root &lt;产品根&gt;</c> 覆盖默认根 <c>%LOCALAPPDATA%\XingYuan</c>：
/// 自测必须能在临时目录里跑，不能碰用户真实的那一份。
/// </para>
/// </summary>
internal static class Program
{
    /// <summary>ATTACH_PARENT_PROCESS：WinExe 默认没有控制台，得借父进程的。</summary>
    private const uint AttachParentProcess = 0xFFFFFFFF;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            return app.Run(new MainWindow());
        }

        return RunCommand(args);
    }

    /// <summary>无人值守入口：一条命令、一行结果、一个退出码。</summary>
    private static int RunCommand(string[] args)
    {
        EnableConsole();

        // 命令与参数都不挑顺序：先用开关名认出命令，再刨掉 --root 的值，剩下的第一个普通参数就是服区。
        var command = args.FirstOrDefault(a =>
            string.Equals(a, "--apply", StringComparison.OrdinalIgnoreCase)
            || string.Equals(a, "--restore", StringComparison.OrdinalIgnoreCase)
            || string.Equals(a, "--status", StringComparison.OrdinalIgnoreCase));
        if (command is null)
        {
            WriteUsage($"未知参数：{args[0]}");
            return 1;
        }

        var verb = command.ToLowerInvariant();
        var root = RootOf(args);
        var region = RegionOf(args, root);
        if (string.IsNullOrWhiteSpace(region))
        {
            WriteUsage($"{verb} 缺少服区参数");
            return 1;
        }

        var applier = new PatchApplier(root);
        switch (verb)
        {
            case "--apply":
                var applied = applier.Apply(region, PaletteCatalog.BuiltInBaseline(region));
                return Report(region, "apply", applied);

            case "--restore":
                var restored = applier.Restore(region);
                return Report(region, "restore", restored);

            default:
                // 状态是只读探测：漂移也是一种“查得出来的状态”，不算命令失败。
                Console.WriteLine($"status {region} {applier.Inspect(region)}");
                return 0;
        }
    }

    /// <summary>把结果打成一行：成功给 ok，失败给具名原因（批处理直接 grep 得到）。</summary>
    private static int Report(string region, string action, PatchResult result)
    {
        Console.WriteLine(result.Ok
            ? $"{action} {region} ok"
            : $"{action} {region} {result.Reason}");
        return result.Ok ? 0 : 1;
    }

    /// <summary>取服区 id：跳过开关和 <c>--root</c> 的值，剩下的第一个普通参数就是它。</summary>
    private static string? RegionOf(string[] args, string? rootValue)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var value = args[i].Trim();
            if (value.StartsWith("--", StringComparison.Ordinal)) continue;
            if (!string.IsNullOrEmpty(rootValue) && string.Equals(value, rootValue, StringComparison.Ordinal)) continue;
            return value;
        }

        return null;
    }

    /// <summary>取 <c>--root &lt;路径&gt;</c>；没给就返回 <c>null</c>（由 <see cref="PatchPaths.Resolve"/> 落到默认根）。</summary>
    private static string? RootOf(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--root", StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1].Trim();
            }
        }

        return null;
    }

    /// <summary>WinExe 默认没有标准输出：接上父进程控制台，并尽量把编码设成 UTF-8。</summary>
    private static void EnableConsole()
    {
        AttachConsole(AttachParentProcess);
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch (IOException ex)
        {
            // 被计划任务/服务直接拉起时没有可接的控制台：结论仍走标准输出，不影响退出码。
            Console.Error.WriteLine($"console-encoding-skipped: {ex.Message}");
        }
    }

    private static void WriteUsage(string reason)
    {
        Console.WriteLine(reason);
        Console.WriteLine("用法：XingYuan.VisualPatch.exe [--root <产品根>] --apply|--restore|--status <region>（顺序不限）");
        Console.WriteLine("不带参数启动界面。");
    }
}
