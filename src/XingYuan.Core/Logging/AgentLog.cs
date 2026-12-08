using System.Collections.Concurrent;

namespace XingYuan.Core.Logging;

public enum LogLevel
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3,
}

public sealed record LogEntry(DateTimeOffset At, LogLevel Level, string Message, string Scope);

/// <summary>
/// 轻量结构化日志：文件按日滚动 + 内存环形缓冲给 UI / 诊断包。
/// 不引第三方日志库，Phase 0 只需要“能定位到哪一步炸的”。
/// </summary>
public sealed class AgentLog : IDisposable
{
    private readonly ConcurrentQueue<LogEntry> _recent = new();
    private readonly object _fileGate = new();
    private readonly string _directory;
    private readonly int _recentLimit;
    private readonly bool _toConsole;
    private StreamWriter? _writer;
    private DateTime _writerDay = DateTime.MinValue;

    public AgentLog(string directory, string scope = "worker", int recentLimit = 2000, bool toConsole = true)
    {
        _directory = directory;
        Scope = scope;
        _recentLimit = recentLimit;
        _toConsole = toConsole;
        Directory.CreateDirectory(directory);
    }

    public string Scope { get; set; }

    public LogLevel MinimumLevel { get; set; } = LogLevel.Info;

    public string CurrentFile => Path.Combine(_directory, $"{Scope}-{DateTime.Now:yyyyMMdd}.log");

    public void Debug(string message) => Write(LogLevel.Debug, message);

    public void Info(string message) => Write(LogLevel.Info, message);

    public void Warn(string message) => Write(LogLevel.Warn, message);

    public void Error(string message) => Write(LogLevel.Error, message);

    public void Write(LogLevel level, string message)
    {
        if (level < MinimumLevel) return;

        var entry = new LogEntry(DateTimeOffset.Now, level, message, Scope);
        _recent.Enqueue(entry);
        while (_recent.Count > _recentLimit)
        {
            _recent.TryDequeue(out _);
        }

        var line = $"{entry.At:HH:mm:ss.fff} {Tag(level)} {message}";
        if (_toConsole) Console.WriteLine(line);

        lock (_fileGate)
        {
            Roll();
            try
            {
                // FileShare.ReadWrite：双开时两个进程写同一个日志文件不能把对方写崩。
                // 日志失败一律吞掉——日志坏了不能让 Worker 起不来（实测过这条）。
                _writer ??= new StreamWriter(
                    new FileStream(CurrentFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
                    System.Text.Encoding.UTF8);
                _writer.WriteLine(line);
                _writer.Flush();
            }
            catch (IOException)
            {
                _writer?.Dispose();
                _writer = null;
            }
        }
    }

    public IReadOnlyList<LogEntry> Snapshot(int max = 200)
        => _recent.Reverse().Take(max).Reverse().ToArray();

    private void Roll()
    {
        var today = DateTime.Now.Date;
        if (today == _writerDay && _writer is not null) return;
        _writer?.Dispose();
        _writer = null;
        _writerDay = today;
    }

    private static string Tag(LogLevel level) => level switch
    {
        LogLevel.Debug => "DBG",
        LogLevel.Info => "INF",
        LogLevel.Warn => "WRN",
        _ => "ERR",
    };

    public void Dispose()
    {
        lock (_fileGate)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }
}
