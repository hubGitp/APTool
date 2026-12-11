using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace XingYuan.Core.Gacha;

/// <summary>一次隔离子进程的结果。<see cref="Reason"/> 只在失败时非空。</summary>
/// <param name="Ok">退出码为 0 且没有超时/取消。</param>
/// <param name="ExitCode">退出码；没跑起来或被杀时是 <c>-1</c>。</param>
/// <param name="Output">标准输出（原样，没 trim）。</param>
/// <param name="Reason">具名原因：<c>ocr-unavailable</c> / <c>ocr-timeout</c> / <c>ocr-cancelled</c> / <c>ocr-failed:&lt;exit&gt;</c>。</param>
public sealed record OcrRunResult(bool Ok, int ExitCode, string Output, string? Reason)
{
    /// <summary>失败。</summary>
    public static OcrRunResult Fail(string reason) => new(false, -1, string.Empty, reason);
}

/// <summary>
/// 外部识别引擎（Tesseract）的宿主：找二进制、找模型、在隔离子进程里跑一次。
///
/// <para>
/// 三条硬约束（计划 3-4 第二节第 2 条）：
/// <list type="number">
/// <item>每次识别是独立子进程，超时或取消一律 <c>Kill(entireProcessTree: true)</c>，绝不留孤儿进程；</item>
/// <item>不用 shell 拼命令行（<see cref="ProcessStartInfo.ArgumentList"/>），图片路径里有空格/引号也安全；</item>
/// <item>没有二进制就稳定降级成 <c>ocr-unavailable</c>：本机没装不该让整条导入链挂住或抛异常。</item>
/// </list>
/// </para>
///
/// <para>
/// 模型目录固定 <c>&lt;dataRoot&gt;/ocr/tessdata</c>、二进制固定 <c>&lt;dataRoot&gt;/ocr/tesseract/tesseract.exe</c>，
/// 与 <c>data/ocr/manifest.json</c> 的记录一一对应；用本机 PATH 上的 tesseract 时，模型由它自己的安装提供。
/// </para>
/// </summary>
public static class OcrHostRunner
{
    /// <summary>单张截图上限 20 秒（计划 3-4：每张上限 20 秒）。</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);

    /// <summary>随包发布的二进制名。</summary>
    public const string BinaryName = "tesseract.exe";

    /// <summary>首版支持的识别语言（简中 + 英）。</summary>
    public static readonly string[] RequiredModels = ["chi_sim", "eng"];

    /// <summary>缺二进制。</summary>
    public const string ReasonUnavailable = "ocr-unavailable";

    /// <summary>tessdata 里缺模型文件。</summary>
    public const string ReasonModelMissing = "ocr-model-missing";

    /// <summary>随包二级制目录：<c>&lt;dataRoot&gt;/ocr/tesseract</c>。</summary>
    public static string BinaryDirectory(string dataRoot) => Path.Combine(dataRoot, "ocr", "tesseract");

    /// <summary>模型目录：<c>&lt;dataRoot&gt;/ocr/tessdata</c>。</summary>
    public static string TessdataDirectory(string dataRoot) => Path.Combine(dataRoot, "ocr", "tessdata");

    /// <summary>
    /// 找二进制：先看随包目录，再沿 <c>PATH</c> 找。
    /// <paramref name="pathOverride"/> 非 <c>null</c> 时只按它找（空串＝强制「当作没装」，
    /// 测试与诊断用它把结果钉死，不受开发机装了什么影响）。
    /// <summary>随包二进制目录：<c>&lt;dataRoot&gt;/ocr/tesseract</c>。</summary>
    public static string? Locate(string? dataRoot, string? pathOverride = null)
    {
        if (pathOverride is not null) return Search(pathOverride);
        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            var bundled = Path.Combine(BinaryDirectory(dataRoot), BinaryName);
            if (File.Exists(bundled)) return bundled;
        }

        return Search(Environment.GetEnvironmentVariable("PATH"));
    }

    /// <summary>随包目录里的二进制是不是这一份（是才要求 <c>tessdata</c> 齐）。</summary>
    public static bool IsBundled(string binary, string? dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot)) return false;
        var directory = Path.GetDirectoryName(binary);
        return directory is not null
            && string.Equals(
                Path.TrimEndingDirectorySeparator(directory),
                Path.TrimEndingDirectorySeparator(BinaryDirectory(dataRoot)),
                StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>缺哪个模型文件；齐了返回 <c>null</c>。</summary>
    public static string? MissingModel(string? dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot)) return RequiredModels[0];
        var tessdata = TessdataDirectory(dataRoot);
        foreach (var model in RequiredModels)
        {
            if (!File.Exists(Path.Combine(tessdata, model + ".traineddata"))) return model;
        }

        return null;
    }

    /// <summary>
    /// 在隔离子进程里跑一次。超时与取消都会杀掉整棵进程树并返回具名原因，
    /// 不抛异常——调用方只处理 <see cref="OcrRunResult"/>。
    /// </summary>
    public static OcrRunResult Run(
        string binary,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(binary)) return OcrRunResult.Fail(ReasonUnavailable);
        if (cancellationToken.IsCancellationRequested) return OcrRunResult.Fail("ocr-cancelled");

        var start = new ProcessStartInfo(binary)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(binary) ?? AppContext.BaseDirectory,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        Process? process;
        try
        {
            process = Process.Start(start);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            // 二进制在但起不来（缺依赖 DLL / 位数不对 / 无执行权限）＝与「没装」同一处置。
            return OcrRunResult.Fail(ReasonUnavailable);
        }

        if (process is null) return OcrRunResult.Fail(ReasonUnavailable);

        using (process)
        {
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            var budget = (long)Math.Max(1, timeout.TotalMilliseconds);
            var deadline = Environment.TickCount64 + budget;
            while (!process.WaitForExit((int)Math.Min(Math.Max(1, deadline - Environment.TickCount64), 50)))
            {
                if (cancellationToken.IsCancellationRequested || Environment.TickCount64 >= deadline)
                {
                    var reason = cancellationToken.IsCancellationRequested ? "ocr-cancelled" : "ocr-timeout";
                    Kill(process);
                    return OcrRunResult.Fail(reason);
                }
            }

            // 不带参的 WaitForExit 才会等重定向流收干净，否则输出可能只拿到一半。
            process.WaitForExit();
            string output;
            try
            {
                output = stdout.GetAwaiter().GetResult();
                _ = stderr.GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or AggregateException)
            {
                return OcrRunResult.Fail("ocr-failed:stream");
            }

            return process.ExitCode == 0
                ? new OcrRunResult(true, 0, output, null)
                : new OcrRunResult(false, process.ExitCode, output, "ocr-failed:" + process.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(2000);
        }
        catch (Exception ex) when (ex is SystemException or NotSupportedException)
        {
            // 进程可能刚好自己退出了（Kill 落空是正常竞态），或平台不允许杀进程树：
            // 这里没有补救手段，也不能因此让调用方以为识别成功——原因由调用点给。
        }
    }

    private static string? Search(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string candidate;
            try
            {
                candidate = Path.Combine(directory.Trim('"'), BinaryName);
            }
            catch (ArgumentException)
            {
                // PATH 里混进非法路径（引号没配平、含通配符）时跳过这一项，别让整次识别因为别人写坏 PATH 而失败。
                continue;
            }

            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }
}
