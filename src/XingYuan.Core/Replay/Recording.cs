using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using XingYuan.Core.Diagnostics;
using XingYuan.Core.Frames;

namespace XingYuan.Core.Replay;

/// <summary>回放里动作的种类。故意只保留“能等价重演”的原子操作，复合动作由任务侧拆开。</summary>
public enum ReplayActionKind
{
    Move = 0,
    ButtonDown = 1,
    ButtonUp = 2,
    KeyDown = 3,
    KeyUp = 4,
    Scroll = 5,
}

/// <summary>
/// 一条被记录的动作。<paramref name="A"/>/<paramref name="B"/> 复用：Move/Down/Up 是屏幕坐标，
/// Key* 是虚拟键码（B 恒 0），Scroll 是滚动格数。
/// <paramref name="FrameSeq"/> 记录“按下时看到的是第几帧”，回放时用来验证帧序是否跟上。
/// </summary>
public readonly record struct RecordedAction(ReplayActionKind Kind, int A, int B, int FrameSeq, double TimeMs)
{
    /// <summary>
    /// 规范化描述。**故意不含 TimeMs，也不含 FrameSeq**：
    /// 回放要判的是“动作序列一致”，时间会随机器负载抖；帧序号在录制时是采集的全局序号、
    /// 回放时是自己的计数，本来就不可能相同。帧序号只留在 <see cref="ToString"/> 里做对齐诊断。
    /// </summary>
    public string Canonical => string.Create(CultureInfo.InvariantCulture, $"{Kind}|{A}|{B}");

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Kind}({A},{B})@f{FrameSeq}");
}

/// <summary>帧索引条目。像素本体在 `frames.bin` 里按 Offset/Length 定位。</summary>
public sealed record RecordedFrame(
    int Sequence,
    double TimeMs,
    int Width,
    int Height,
    int Stride,
    long Offset,
    long Length);

/// <summary>录制目录的元信息（`meta.json`），也是打开录制时校验“能不能回放”的第一道门。</summary>
public sealed record RecordingMeta(
    int Version,
    string CreatedAt,
    int Width,
    int Height,
    string Format,
    RectI ClientRect,
    int FrameCount,
    int ActionCount)
{
    public int BytesPerPixel => Format == nameof(PixelFormat.Bgr24) ? 3 : 4;
}

/// <summary>动作序列的规范化与哈希：回放 5 次是否一致，靠它判定。</summary>
public static class ActionSequence
{
    public static string Hash(IEnumerable<RecordedAction> actions)
    {
        var sb = new StringBuilder();
        foreach (var action in actions)
        {
            sb.Append(action.Canonical).Append('\n');
        }

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(bytes)[..16];
    }

    /// <summary>把两条序列逐条比较，返回第一条不同的下标（-1 表示完全一致），用于失败时给出可查的证据。</summary>
    public static int FirstDifference(IReadOnlyList<RecordedAction> expected, IReadOnlyList<RecordedAction> actual)
    {
        var n = Math.Min(expected.Count, actual.Count);
        for (var i = 0; i < n; i++)
        {
            if (expected[i].Canonical != actual[i].Canonical) return i;
        }

        return expected.Count == actual.Count ? -1 : n;
    }
}

/// <summary>
/// 录制写入器：帧像素进 `frames.bin`（紧凑二进制），帧索引与动作进两份 jsonl。
/// 之所以不存 PNG：回放要的是“和采集时一模一样的字节”，解压一次就多一次像素被改的机会。
/// </summary>
public sealed class RecordingWriter : IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _gate = new();
    private readonly FileStream _pixels;
    private readonly StreamWriter _frameIndex;
    private readonly StreamWriter _actions;
    private readonly string _directory;
    private readonly RectI _clientRect;
    private readonly long _startedTicks = Clock.NowTicks();
    private readonly int _width;
    private readonly int _height;
    private readonly int _stride;
    private readonly PixelFormat _format;

    private int _frames;
    private int _actionCount;
    private bool _closed;
    private volatile bool _writeFailed;

    private RecordingWriter(string directory, int width, int height, int stride, PixelFormat format, RectI clientRect)
    {
        _directory = directory;
        _width = width;
        _height = height;
        _stride = stride;
        _format = format;
        _clientRect = clientRect;
        _pixels = new FileStream(Path.Combine(directory, "frames.bin"), FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
        _frameIndex = new StreamWriter(Path.Combine(directory, "frames.jsonl"), false, Encoding.UTF8);
        _actions = new StreamWriter(Path.Combine(directory, "actions.jsonl"), false, Encoding.UTF8);
    }

    public string Directory => _directory;

    public int FrameCount { get { lock (_gate) return _frames; } }
    public bool WriteFailed => _writeFailed;
    public long PixelBytes { get { lock (_gate) return _pixels.Position; } }

    public int ActionCount { get { lock (_gate) return _actionCount; } }

    /// <summary>按第一帧的真实几何建录制（尺寸/格式变了就不再接受后续帧，宁可停止也不混录）。</summary>
    public static RecordingWriter Create(string rootDirectory, string name, FrameMeta meta)
    {
        var directory = Path.Combine(rootDirectory, "recordings", SanitizeName(name));
        System.IO.Directory.CreateDirectory(directory);
        return new RecordingWriter(directory, meta.Width, meta.Height, meta.Stride, meta.Format, meta.ClientRect);
    }

    /// <summary>
    /// 录制名只允许字母数字与 `-_.`：名字来自 IPC 命令，直接拼进路径就等于允许 `..\..\` 写到任意目录。
    /// 非法字符一律替换掉，空名给一个时间戳兜底。
    /// </summary>
    public static string SanitizeName(string name)
    {
        var cleaned = new string((name ?? string.Empty)
            .Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.')
            .ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? $"rec-{DateTime.Now:yyyyMMdd-HHmmss}" : cleaned;
    }

    public double NowMs() => Clock.TicksToMs(Clock.NowTicks() - _startedTicks);

    /// <summary>写入一帧；尺寸/格式与录制头不一致时返回 false（调用方应停止录制，而不是录一段废数据）。</summary>
    public bool TryAppendFrame(FrameMeta meta, ReadOnlySpan<byte> pixels)
    {
        lock (_gate)
        {
            if (_closed) return false;
            if (meta.Width != _width || meta.Height != _height || meta.Stride != _stride || meta.Format != _format) return false;

            var needed = meta.Stride * meta.Height;
            if (pixels.Length < needed) return false;

            var offset = _pixels.Position;
            _pixels.Write(pixels[..needed]);
            _frames++;
            var entry = new RecordedFrame(_frames, NowMs(), _width, _height, _stride, offset, needed);
            _frameIndex.WriteLine(JsonSerializer.Serialize(entry, Json));
            return true;
        }
    }

    public void AppendAction(RecordedAction action)
    {
        lock (_gate)
        {
            if (_closed || _writeFailed) return;
            try
            {
                _actions.WriteLine(JsonSerializer.Serialize(action, Json));
                _actionCount++;
            }
            catch (IOException) { _writeFailed = true; }
            catch (UnauthorizedAccessException) { _writeFailed = true; }
        }
    }

    /// <summary>收尾并写 `meta.json`；返回可直接拿去回放的目录。</summary>
    public RecordingMeta Close()
    {
        lock (_gate)
        {
            if (!_closed)
            {
                _closed = true;
                // Dispose 会刷缓冲区。某一个写入失败时，剩余句柄仍必须关闭。
                try { _actions.Dispose(); }
                finally
                {
                    try { _frameIndex.Dispose(); }
                    finally { _pixels.Dispose(); }
                }
            }

            var meta = new RecordingMeta(1, DateTimeOffset.Now.ToString("O"), _width, _height,
                _format.ToString(), _clientRect, _frames, _actionCount);
            if (_writeFailed) throw new IOException("录制文件不完整");
            File.WriteAllText(Path.Combine(_directory, "meta.json"), JsonSerializer.Serialize(meta, Json));
            return meta;
        }
    }

    public void Invalidate() => _writeFailed = true;

    public void Dispose() => Close();
}

/// <summary>录制目录的清理策略：录制是 GB 级素材，不清理迟早把用户盘塞满。</summary>
public static class RecordingHousekeeping
{
    /// <summary>只保留最近 <paramref name="keep"/> 段录制，其余整目录删除。启动时调一次即可。</summary>
    public static int Prune(string rootDirectory, int keep = 10)
    {
        var root = Path.Combine(rootDirectory, "recordings");
        if (!Directory.Exists(root)) return 0;

        var dirs = new DirectoryInfo(root).EnumerateDirectories()
            .OrderByDescending(d => d.LastWriteTimeUtc)
            .ToList();
        var removed = 0;
        foreach (var dir in dirs.Skip(Math.Max(0, keep)))
        {
            try
            {
                dir.Delete(true);
                removed++;
            }
            catch
            {
                // 删不掉（被占用/权限）不算错误：下次启动再试，不能因此拒绝启动 Worker
            }
        }

        return removed;
    }
}

/// <summary>只读录制。帧按需读（一次一帧），不整段读进内存——10 分钟 1080p 录制是 GB 级。</summary>
public sealed class Recording : IDisposable
{
    private readonly FileStream _pixels;
    private readonly List<RecordedFrame> _frames;
    private readonly List<RecordedAction> _actions;

    private Recording(RecordingMeta meta, List<RecordedFrame> frames, List<RecordedAction> actions, FileStream pixels)
    {
        Meta = meta;
        _frames = frames;
        _actions = actions;
        _pixels = pixels;
    }

    public RecordingMeta Meta { get; }

    public IReadOnlyList<RecordedFrame> Frames => _frames;

    public IReadOnlyList<RecordedAction> Actions => _actions;

    public static Recording Open(string directory)
    {
        var metaPath = Path.Combine(directory, "meta.json");
        if (!File.Exists(metaPath)) throw new FileNotFoundException("recording-meta-missing", metaPath);

        var meta = JsonSerializer.Deserialize<RecordingMeta>(File.ReadAllText(metaPath))
                   ?? throw new InvalidDataException("recording-meta-invalid");

        var frames = ReadJsonLines<RecordedFrame>(Path.Combine(directory, "frames.jsonl"));
        var actions = ReadJsonLines<RecordedAction>(Path.Combine(directory, "actions.jsonl"));
        var pixels = new FileStream(Path.Combine(directory, "frames.bin"), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        return new Recording(meta, frames, actions, pixels);
    }

    /// <summary>读第 <paramref name="index"/> 帧的像素（长度 = stride*height）。</summary>
    public byte[] ReadFramePixels(int index)
    {
        var entry = _frames[index];
        var buffer = new byte[entry.Length];
        _pixels.Position = entry.Offset;
        var read = 0;
        while (read < buffer.Length)
        {
            var n = _pixels.Read(buffer, read, buffer.Length - read);
            if (n <= 0) throw new EndOfStreamException($"recording-frame-truncated:{index}");
            read += n;
        }

        return buffer;
    }

    private static List<T> ReadJsonLines<T>(string path)
    {
        var list = new List<T>();
        if (!File.Exists(path)) return list;
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var item = JsonSerializer.Deserialize<T>(line);
            if (item is not null) list.Add(item);
        }

        return list;
    }

    public void Dispose() => _pixels.Dispose();
}
