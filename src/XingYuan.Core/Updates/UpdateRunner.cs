using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace XingYuan.Core.Updates;

/// <summary>
/// 独立更新器的一次运行参数：装到哪、从哪暂存、等谁退出、结果写在哪。
/// 参数解析、互斥名、结果文件都在这里，App、更新器本体与冒烟共用一个实现。
/// </summary>
public sealed record UpdateRunOptions(
    string InstallDir,
    string StagingDir,
    string ManifestPath,
    string ResultPath,
    string BackupDir,
    IReadOnlyList<int> WaitProcessIds,
    TimeSpan WaitTimeout);

/// <summary>
/// 独立更新器本体：等 App 与本次服务进程真的退出 → 拿安装范围内的更新互斥 → 交给
/// <see cref="UpdateApplier"/> 覆盖/回滚 → 把中文结果写进结果文件。
/// 超时或互斥被占时一个文件都不动，暂存保留，下次还能重试。
/// </summary>
public static class UpdateRunner
{
    public const int ExitApplied = 0;
    public const int ExitFailed = 1;
    public const int ExitTimeout = 3;
    public const int ExitBusy = 4;

    /// <summary>等进程退出、等互斥的默认上限。</summary>
    public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(120);

    public static bool TryParse(string[] args, out UpdateRunOptions? options, out string reason)
    {
        ArgumentNullException.ThrowIfNull(args);
        options = null;
        reason = string.Empty;
        string? install = null;
        string? staging = null;
        string? manifest = null;
        string? result = null;
        string? backup = null;
        var wait = new List<int>();
        var timeout = (int)DefaultWait.TotalSeconds;

        for (var i = 0; i < args.Length; i++)
        {
            var name = args[i];
            string? Next()
            {
                if (i + 1 >= args.Length) return null;
                i++;
                return args[i];
            }

            switch (name)
            {
                case "--install":
                    install = Next();
                    break;
                case "--staging":
                    staging = Next();
                    break;
                case "--manifest":
                    manifest = Next();
                    break;
                case "--result":
                    result = Next();
                    break;
                case "--backup":
                    backup = Next();
                    break;
                case "--wait":
                    if (int.TryParse(Next(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) && pid > 0)
                    {
                        wait.Add(pid);
                    }

                    break;
                case "--timeout":
                    if (int.TryParse(Next(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
                    {
                        timeout = Math.Clamp(seconds, 1, 3600);
                    }

                    break;
                default:
                    reason = $"不认识的参数：{name}";
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(install))
        {
            reason = "缺 --install（要更新的安装目录）";
            return false;
        }

        if (string.IsNullOrWhiteSpace(staging))
        {
            reason = "缺 --staging（暂存目录）";
            return false;
        }

        if (string.IsNullOrWhiteSpace(manifest))
        {
            reason = "缺 --manifest（更新清单）";
            return false;
        }

        if (string.IsNullOrWhiteSpace(result))
        {
            reason = "缺 --result（结果文件）";
            return false;
        }

        options = new UpdateRunOptions(
            Path.GetFullPath(install),
            Path.GetFullPath(staging),
            Path.GetFullPath(manifest),
            Path.GetFullPath(result),
            Path.GetFullPath(backup ?? Path.Combine(install, "更新备份")),
            wait,
            TimeSpan.FromSeconds(timeout));
        return true;
    }

    /// <summary>把参数拼回命令行（App 拉起更新器、冒烟自测都用它）。</summary>
    public static string BuildArguments(UpdateRunOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var parts = new List<string>
        {
            "--install", Quote(options.InstallDir),
            "--staging", Quote(options.StagingDir),
            "--manifest", Quote(options.ManifestPath),
            "--result", Quote(options.ResultPath),
            "--backup", Quote(options.BackupDir),
            "--timeout", ((int)options.WaitTimeout.TotalSeconds).ToString(CultureInfo.InvariantCulture),
        };
        foreach (var pid in options.WaitProcessIds)
        {
            parts.Add("--wait");
            parts.Add(pid.ToString(CultureInfo.InvariantCulture));
        }

        return string.Join(' ', parts);

        static string Quote(string value) => value.Contains(' ', StringComparison.Ordinal) ? $"\"{value}\"" : value;
    }

    /// <summary>安装范围内的更新互斥：同一个安装目录同时只允许一个更新器动文件。</summary>
    public static string MutexName(string installDir)
    {
        var normalized = Path.GetFullPath(installDir).TrimEnd('\\').ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "Global\\XingYuan-Update-" + Convert.ToHexStringLower(hash)[..16];
    }

    /// <summary>跑一次更新；返回进程退出码（0 成功，3 等进程超时，4 互斥被占，1 失败）。</summary>
    public static int Run(UpdateRunOptions options, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        log ??= _ => { };

        // 1. 等 App 与本次服务进程真的退出：Job Object 纳管失败时没人替我们收尸，Kill() 之后
        //    也可能还有一两百毫秒没退干净，直接覆盖就是“文件占用”。
        var alive = WaitForExit(options.WaitProcessIds, options.WaitTimeout);
        if (alive.Count > 0)
        {
            log($"等进程退出超时：{string.Join(", ", alive)}");
            return Finish(options, ExitTimeout, false,
                $"等进程退出超时（{string.Join("、", alive)} 还在跑）：这次没动任何文件，更新包还在暂存目录里，下次可以重试");
        }

        // 2. 安装范围内的更新互斥：另一次更新正在跑就不插队，也不动文件。
        using var mutex = new Mutex(false, MutexName(options.InstallDir));
        var held = false;
        try
        {
            held = mutex.WaitOne(options.WaitTimeout);
        }
        catch (AbandonedMutexException)
        {
            // 上一个更新器中途挂了，锁被系统收走：接过来继续，属于“可以更新”。
            held = true;
        }

        if (!held)
        {
            log("更新互斥被占：另一个更新器正在处理这个安装目录");
            return Finish(options, ExitBusy, false, "另一个更新器正在处理这个安装目录：这次没动任何文件");
        }

        try
        {
            if (!UpdateManifest.TryLoadFile(options.ManifestPath, out var manifest, out var manifestReason) || manifest is null)
            {
                log($"清单读不出来：{manifestReason}");
                return Finish(options, ExitFailed, false, $"清单读不出来：{manifestReason}");
            }

            var ok = UpdateApplier.TryApply(manifest, options.InstallDir, options.StagingDir, options.BackupDir,
                out var result, out var applyReason);
            var message = ok
                ? $"{result?.Message ?? "已更新"}（写入 {result?.Written ?? 0} 个，跳过 {result?.Skipped ?? 0} 个）"
                : applyReason;
            if (!ok)
            {
                // 备份留着：没恢复回来的文件在它下面，报告里必须说清楚去哪儿找。
                message += $"；已备份到 {result?.BackupDir ?? options.BackupDir}，未恢复的文件按备份路径还原";
            }

            log(message);
            return Finish(options, ok ? ExitApplied : ExitFailed, ok, message);
        }
        finally
        {
            try
            {
                mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // 没握住就退出，不用再释放。
            }
        }
    }

    /// <summary>等这些进程退出；返回超时后还活着的 pid（空 = 都退了）。</summary>
    public static List<int> WaitForExit(IReadOnlyList<int> processIds, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(processIds);
        var alive = new List<int>();
        var deadline = DateTime.UtcNow + timeout;
        foreach (var id in processIds.Distinct())
        {
            System.Diagnostics.Process process;
            try
            {
                process = System.Diagnostics.Process.GetProcessById(id);
            }
            catch (ArgumentException)
            {
                continue; // 已经没了
            }

            using (process)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
                if (!process.WaitForExit((int)Math.Min(remaining.TotalMilliseconds, int.MaxValue)))
                {
                    alive.Add(id);
                }
            }
        }

        return alive;
    }

    /// <summary>读结果文件（给 App 下次启动时报告用）；读不出来返回 null。</summary>
    public static string? ReadResult(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject node) return null;
            var ok = node["ok"]?.GetValue<bool>() ?? false;
            var message = node["message"]?.GetValue<string>() ?? string.Empty;
            var code = node["code"]?.GetValue<int>() ?? ExitFailed;
            return message.Length == 0 ? null : $"{(ok ? "成功" : $"未完成（退出码 {code}）")}：{message}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
            or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static int Finish(UpdateRunOptions options, int code, bool ok, string message)
    {
        var text = new JsonObject
        {
            ["ok"] = ok,
            ["code"] = code,
            ["message"] = message,
            ["finishedAt"] = DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture),
        }.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });

        try
        {
            var dir = Path.GetDirectoryName(options.ResultPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(options.ResultPath, text, new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 结果写不出来也得有个退出码，App 那边最多是“没报告”而不是把更新当成功。
        }

        return code;
    }
}
