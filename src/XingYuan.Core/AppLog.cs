using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;

namespace MapApp;

/// <summary>
/// 全局错误日志：只记录报错与崩溃。
/// - 默认优先写到 %LOCALAPPDATA%\XingYuan\logs，不可写回退到临时目录，最后回退到程序目录；
/// - 线程安全、自身永不抛异常（写失败也只是静默）；
/// - 超过 1.5MB 自动滚存为 error.log.1，只保留一份备份；
/// - 同样的错误 3 秒内只记一次，避免渲染循环里刷屏。
/// </summary>
public static class AppLog
{
    private static readonly object Lock = new();
    private static readonly Dictionary<string, DateTime> LastSame = new();
    private const long MaxBytes = 1536 * 1024;

    private static string _dir = ResolveWritableDir(null);
    private static string _file = Path.Combine(_dir, "error.log");

    public static string Dir { get { lock (Lock) return _dir; } }

    public static string FilePath { get { lock (Lock) return _file; } }

    /// <summary>
    /// 显式设置日志根目录（App 启动时调用一次）。不传则走默认解析：优先
    /// %LOCALAPPDATA%\XingYuan\logs，不可写回退临时目录，最后回退程序目录。
    /// </summary>
    public static void Initialize(string? preferred = null)
    {
        string dir = ResolveWritableDir(preferred);
        lock (Lock)
        {
            _dir = dir;
            _file = Path.Combine(dir, "error.log");
        }
    }

    private static string ResolveWritableDir(string? preferred)
    {
        foreach (var candidate in Candidates(preferred))
            if (TryPrepare(candidate))
                return candidate;
        // 全部失败：仍给程序目录，让写入静默失败而不是把程序带崩。
        return Path.Combine(AppContext.BaseDirectory, "logs");
    }

    private static IEnumerable<string> Candidates(string? preferred)
    {
        if (!string.IsNullOrWhiteSpace(preferred)) yield return preferred!;
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XingYuan", "logs");
        yield return Path.Combine(Path.GetTempPath(), "XingYuan", "logs");
        yield return Path.Combine(AppContext.BaseDirectory, "logs");
    }

    private static bool TryPrepare(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, ".write-probe-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>普通事件不再写入 error.log；保留接口避免旧调用点到处改。</summary>
    public static void Info(string source, string message)
    {
        // error.log 只保留错误和崩溃记录
    }

    /// <summary>错误；ex 可为 null（只有一句话的错误）。context 用于补充当时的运行状态。</summary>
    public static void Error(string source, Exception? ex, string? context = null)
    {
        var sb = new StringBuilder();
        if (context != null) sb.AppendLine("  " + context);
        if (ex != null) AppendException(sb, ex, 0);
        Write("ERROR", source, ex?.Message ?? "未知错误", sb.ToString().TrimEnd());
    }

    private static void AppendException(StringBuilder sb, Exception ex, int depth)
    {
        var pad = new string(' ', depth * 2);
        sb.AppendLine($"{pad}{ex.GetType().FullName}: {ex.Message}");
        if (!string.IsNullOrWhiteSpace(ex.StackTrace))
        {
            sb.AppendLine($"{pad}堆栈:");
            foreach (var line in ex.StackTrace!.Split('\n'))
                sb.AppendLine($"{pad}  {line.TrimEnd()}");
        }
        if (ex is AggregateException ag)
            foreach (var inner in ag.InnerExceptions)
                AppendException(sb, inner, depth + 1);
        else if (ex.InnerException != null)
        {
            sb.AppendLine($"{pad}内部异常:");
            AppendException(sb, ex.InnerException, depth + 1);
        }
    }

    private static void Write(string level, string source, string message, string? detail)
    {
        try
        {
            lock (Lock)
            {
                // 3 秒内同一条错误只记一次
                if (level == "ERROR")
                {
                    var key = source + "|" + message;
                    var now = DateTime.Now;
                    if (LastSame.TryGetValue(key, out var last) &&
                        (now - last).TotalSeconds < 3)
                        return;
                    LastSame[key] = now;
                    if (LastSame.Count > 200) LastSame.Clear();
                }

                var dir = _dir;
                var file = _file;
                Directory.CreateDirectory(dir);
                RotateIfNeeded(file, dir);

                var sb = new StringBuilder();
                sb.Append('[').Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append("] ");
                sb.Append('[').Append(level).Append("] ");
                sb.Append('[').Append(source).Append("] ");
                sb.AppendLine(message);
                sb.AppendLine($"  版本: {AppVersion()}  进程: {Environment.ProcessId}  " +
                              $"线程: {Environment.CurrentManagedThreadId}  " +
                              $"内存: {GC.GetTotalMemory(false) / 1048576}MB");
                if (!string.IsNullOrEmpty(detail))
                    sb.AppendLine(detail);
                sb.AppendLine();

                File.AppendAllText(file, sb.ToString(), new UTF8Encoding(false));
            }
        }
        catch
        {
            // 日志本身不能把程序带崩
        }
    }

    private static void RotateIfNeeded(string file, string dir)
    {
        try
        {
            if (!File.Exists(file)) return;
            if (new FileInfo(file).Length < MaxBytes) return;
            var bak = Path.Combine(dir, "error.log.1");
            if (File.Exists(bak)) File.Delete(bak);
            File.Move(file, bak);
        }
        catch { }
    }

    private static string AppVersion()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var v = asm.GetName().Version;
            return v == null ? "?" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
        catch { return "?"; }
    }
}
