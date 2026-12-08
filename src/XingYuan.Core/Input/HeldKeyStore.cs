using System.Text.Json;

namespace XingYuan.Core.Input;

/// <summary>
/// “当前按下的键/鼠标键”落盘台账。存在的唯一理由：Worker 被强杀（Job Object、任务管理器）
/// 时不会执行任何清理代码，SendInput 注入的按键会卡在系统里。把台账写盘，
/// 下次启动先按台账抬一遍，就能把“异常退出无按键卡死”从“靠运气”变成“可验证”。
///
/// 写入 200ms 去抖：按键本来就稀疏，鼠标键在连点时会有两次小文件写，
/// 不去抖等于每次点击都碰两次磁盘。
/// </summary>
public sealed class HeldKeyStore : IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private readonly object _gate = new();
    private readonly HashSet<int> _keys = new();
    private readonly HashSet<int> _buttons = new();
    private readonly Timer? _flushTimer;
    private readonly string _path;
    private bool _dirty;
    private bool _disposed;

    public HeldKeyStore(string path)
    {
        _path = path;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _flushTimer = new Timer(_ => FlushIfDirty(), null, 200, 200);
    }

    public string FilePath => _path;

    public int HeldKeyCount { get { lock (_gate) return _keys.Count; } }

    public int HeldButtonCount { get { lock (_gate) return _buttons.Count; } }

    public void TrackKey(int virtualKey)
    {
        lock (_gate)
        {
            if (_keys.Add(virtualKey)) _dirty = true;
        }
    }

    public void UntrackKey(int virtualKey)
    {
        lock (_gate)
        {
            if (_keys.Remove(virtualKey)) _dirty = true;
        }
    }

    public void TrackButton(int button)
    {
        lock (_gate)
        {
            if (_buttons.Add(button)) _dirty = true;
        }
    }

    public void UntrackButton(int button)
    {
        lock (_gate)
        {
            if (_buttons.Remove(button)) _dirty = true;
        }
    }

    /// <summary>全部抬起后清空台账（ReleaseAll 之后调）。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            if (_keys.Count == 0 && _buttons.Count == 0)
            {
                _dirty = true;
                return;
            }

            _keys.Clear();
            _buttons.Clear();
            _dirty = true;
        }
    }

    /// <summary>同步落盘（退出路径必须调，不能只依赖定时器）。</summary>
    public void Flush()
    {
        int[] keys;
        int[] buttons;
        lock (_gate)
        {
            keys = _keys.ToArray();
            buttons = _buttons.ToArray();
            _dirty = false;
        }

        try
        {
            var json = JsonSerializer.Serialize(new HeldSnapshot(keys, buttons), Json);
            // 先写临时文件再替换：进程正好在写的瞬间被杀，也不会留下半截 JSON
            var temp = _path + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, _path, overwrite: true);
        }
        catch
        {
            // 台账写不了不是致命问题：宁可少一层崩溃保护，也不能让输入线程抛异常
        }
    }

    private void FlushIfDirty()
    {
        bool dirty;
        lock (_gate) dirty = _dirty;
        if (dirty && !_disposed) Flush();
    }

    /// <summary>读取上一次运行留下的台账（不创建实例，供启动时清理）。空文件/坏文件返回空。</summary>
    public static HeldSnapshot ReadStale(string path)
    {
        try
        {
            if (!File.Exists(path)) return HeldSnapshot.Empty;
            var snapshot = JsonSerializer.Deserialize<HeldSnapshot>(File.ReadAllText(path));
            return snapshot ?? HeldSnapshot.Empty;
        }
        catch
        {
            return HeldSnapshot.Empty;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _flushTimer?.Dispose();
        Flush();
    }

    public sealed record HeldSnapshot(int[] Keys, int[] Buttons)
    {
        public static readonly HeldSnapshot Empty = new(Array.Empty<int>(), Array.Empty<int>());
    }
}
