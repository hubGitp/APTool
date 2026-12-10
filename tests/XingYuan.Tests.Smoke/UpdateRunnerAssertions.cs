using System.Security.Cryptography;
using System.Text;
using XingYuan.Core.Updates;

/// <summary>
/// P1-08：独立更新器。App 不能覆盖自己正在用的文件，退出后也没法继续干活，所以「覆盖/回滚」
/// 挪到单独进程里做。这里只验这段跨进程约定的四件事：
/// 参数能不能原样拼回命令行、等进程超时与互斥被占时**一个文件都不许动**、
/// 正常跑完真的换文件并把中文结果写进结果文件、同一版本重跑只说「已是最新」。
/// 全部在本机临时目录里跑，不依赖网络与发布包。
/// </summary>
internal static class UpdateRunnerAssertions
{
    public static void Run(Action<bool, string> check)
    {
        ArgumentRules(check);
        RunnerRules(check);
    }

    private static void ArgumentRules(Action<bool, string> check)
    {
        check(!UpdateRunner.TryParse([], out var none, out var noneReason) && none is null &&
              noneReason.Contains("--install", StringComparison.Ordinal),
            "更 更新器缺参数直接拒绝，并说明缺哪一项");

        check(!UpdateRunner.TryParse(["--install", "x", "--staging", "y", "--manifest", "z"], out _, out var noResult) &&
              noResult.Contains("--result", StringComparison.Ordinal),
            "更 更新器缺结果文件路径要拒绝（否则更新完没人知道成没成）");

        check(!UpdateRunner.TryParse(
                  ["--install", "x", "--staging", "y", "--manifest", "z", "--result", "r", "--乱写", "1"],
                  out _, out var unknown) && unknown.Contains("不认识的参数", StringComparison.Ordinal),
            "更 更新器不认识的参数要拒绝，不猜用户意思");

        // 互斥名按安装目录归一化：同一个目录大小写/末尾斜杠不同必须是同一把锁，不同目录不能撞。
        var dir = Path.Combine(Path.GetTempPath(), "XingYuan更新互斥名");
        check(UpdateRunner.MutexName(dir) == UpdateRunner.MutexName(dir + "\\") &&
              UpdateRunner.MutexName(dir) == UpdateRunner.MutexName(dir.ToUpperInvariant()),
            "更 更新互斥名按安装目录归一化：大小写与末尾斜杠不影响");
        check(UpdateRunner.MutexName(dir) != UpdateRunner.MutexName(dir + "2"),
            "更 不同安装目录用不同的更新互斥");
        check(UpdateRunner.MutexName(dir).StartsWith("Global\\", StringComparison.Ordinal),
            "更 更新互斥是全局范围内的（不同会话也不会同时改同一个目录）");
    }

    private static void RunnerRules(Action<bool, string> check)
    {
        var root = NewTempDir("runner");
        try
        {
            // 安装目录故意带空格与中文：App 拉起更新器时命令行要能原样传对。
            var target = Path.Combine(root, "安装 目录");
            var staging = Path.Combine(root, "更新包");
            var backup = Path.Combine(root, "更新备份");
            var manifestPath = Path.Combine(root, "清单.json");
            var resultPath = Path.Combine(root, "更新", "上次更新结果.json");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "变了.txt"), "旧内容", Utf8);
            File.WriteAllText(manifestPath, ManifestJson(("变了.txt", "新内容")), Utf8);
            Stage(staging, ("变了.txt", "新内容"));

            var options = new UpdateRunOptions(target, staging, manifestPath, resultPath, backup,
                Array.Empty<int>(), TimeSpan.FromSeconds(5));

            var parsed = UpdateRunner.TryParse(SplitArguments(UpdateRunner.BuildArguments(options)), out var back, out _);
            check(parsed && back is not null &&
                  back.InstallDir == Path.GetFullPath(target) &&
                  back.StagingDir == Path.GetFullPath(staging) &&
                  back.ResultPath == Path.GetFullPath(resultPath) &&
                  back.WaitTimeout == TimeSpan.FromSeconds(5),
                "更 参数能拼回命令行再解析回来（含空格与中文路径）");

            // 等进程超时：拿本进程当「还在跑的那个」，退出码必须是 3，且目标与暂存都原样留着。
            var timedOut = UpdateRunner.Run(
                options with { WaitProcessIds = [Environment.ProcessId], WaitTimeout = TimeSpan.FromSeconds(1) },
                _ => { });
            check(timedOut == UpdateRunner.ExitTimeout, "更 等进程超时返回退出码 3，不硬着头皮覆盖");
            check(File.ReadAllText(Path.Combine(target, "变了.txt")) == "旧内容", "更 等进程超时后一个文件都没动");
            check(File.Exists(UpdateApplier.ToLocalPath(staging, "变了.txt")),
                "更 超时后更新包还在暂存目录里，下次能重试");
            check(UpdateRunner.ReadResult(resultPath) is { } timeoutText &&
                  timeoutText.Contains("未完成", StringComparison.Ordinal) &&
                  timeoutText.Contains("超时", StringComparison.Ordinal),
                "更 超时也写结果文件，下次启动会说清楚这次没更新成");

            // 互斥被占：另一次更新正在处理同一目录时返回 4，同样不动文件。
            // Mutex 是线程亲和的，所以要在别的线程里握住它来模拟并发更新。
            using var held = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            var holder = new Thread(() =>
            {
                using var mutex = new Mutex(false, UpdateRunner.MutexName(target));
                var got = false;
                try
                {
                    got = mutex.WaitOne(TimeSpan.FromSeconds(10));
                }
                catch (AbandonedMutexException)
                {
                    got = true;
                }

                held.Set();
                release.Wait(TimeSpan.FromSeconds(20));
                if (!got) return;
                try
                {
                    mutex.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                    // 已经没了，不用再释放
                }
            })
            {
                IsBackground = true,
                Name = "更新互斥占位",
            };
            holder.Start();
            check(held.Wait(TimeSpan.FromSeconds(10)), "更 互斥能被另一个线程握住（用来模拟并发更新）");
            var busy = UpdateRunner.Run(options with { WaitTimeout = TimeSpan.FromSeconds(1) }, _ => { });
            release.Set();
            holder.Join(TimeSpan.FromSeconds(5));
            check(busy == UpdateRunner.ExitBusy, "更 互斥被占时返回退出码 4，不插队");
            check(File.ReadAllText(Path.Combine(target, "变了.txt")) == "旧内容", "更 互斥被占时一个文件都没动");
            check(UpdateRunner.ReadResult(resultPath) is { } busyText &&
                  busyText.Contains("另一个更新器", StringComparison.Ordinal),
                "更 互斥被占的结果文件说明是另一个更新器在处理");

            // 正常跑一次：文件真的换新，结果文件读成中文说明。
            var applied = UpdateRunner.Run(options, _ => { });
            check(applied == UpdateRunner.ExitApplied, "更 更新器正常跑完返回退出码 0");
            check(File.ReadAllText(Path.Combine(target, "变了.txt")) == "新内容", "更 更新器真的把文件换成了新内容");
            check(UpdateRunner.ReadResult(resultPath) is { } okText && okText.StartsWith("成功", StringComparison.Ordinal),
                "更 成功结果读成的中文说明以「成功」开头");
            check(UpdateRunner.ReadResult(Path.Combine(root, "没有这个文件.json")) is null, "更 没有结果文件时不乱报");

            // 再跑一次：已经是同一版本，不能重复覆盖，也不能报失败。
            var again = UpdateRunner.Run(options, _ => { });
            check(again == UpdateRunner.ExitApplied && UpdateRunner.ReadResult(resultPath) is { } againText &&
                  againText.Contains("最新", StringComparison.Ordinal),
                "更 同一版本再跑一次只说已是最新，不算失败");

            // 清单读不出来 → 退出码 1，目标目录不动。
            File.Delete(manifestPath);
            var failed = UpdateRunner.Run(options, _ => { });
            check(failed == UpdateRunner.ExitFailed && File.ReadAllText(Path.Combine(target, "变了.txt")) == "新内容",
                "更 清单读不出来时返回退出码 1，目标目录不动");
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>把 BuildArguments 拼出来的命令行拆回参数数组（引号里的空格不拆）。</summary>
    private static string[] SplitArguments(string commandLine)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        foreach (var ch in commandLine)
        {
            if (ch == '"')
            {
                quoted = !quoted;
                continue;
            }

            if (ch == ' ' && !quoted)
            {
                if (current.Length > 0)
                {
                    parts.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0) parts.Add(current.ToString());
        return [.. parts];
    }

    private static string ManifestJson(params (string Path, string Content)[] files)
    {
        var sb = new StringBuilder();
        sb.Append("{\n  \"schema\": 1,\n  \"version\": \"9.9.9\",\n  \"files\": [\n");
        for (var i = 0; i < files.Length; i++)
        {
            sb.Append("    { \"path\": \"").Append(files[i].Path).Append("\", \"size\": ")
                .Append(Utf8.GetByteCount(files[i].Content))
                .Append(", \"sha256\": \"").Append(Hash(files[i].Content)).Append("\" }")
                .Append(i == files.Length - 1 ? "\n" : ",\n");
        }

        sb.Append("  ]\n}");
        return sb.ToString();
    }

    private static string Hash(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(content)));

    private static void Stage(string stagingDir, params (string Path, string Content)[] files)
    {
        foreach (var file in files)
        {
            var path = UpdateApplier.ToLocalPath(stagingDir, file.Path);
            var folder = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
            File.WriteAllText(path, file.Content, Utf8);
        }
    }

    private static string NewTempDir(string tag)
    {
        var path = Path.Combine(Path.GetTempPath(), $"xy-p108-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void Cleanup(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            Directory.Delete(root, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 临时目录清不掉不影响断言结论。
        }
    }
}
