using XingYuan.Core.Input;

namespace XingYuan.Core.Replay;

/// <summary>
/// 录制用输入后端：原样转发给真实后端，同时把每次原子操作记进录制。
/// “转发优先、记录其次”——录制绝不能改变真实操作的时序（鼠标多压 20ms 就可能把游戏操作打歪）。
/// </summary>
public sealed class RecordingInputBackend : IInputBackend
{
    private readonly IInputBackend _inner;
    private readonly RecordingWriter _writer;
    private readonly Func<int> _frameSeq;

    public RecordingInputBackend(IInputBackend inner, RecordingWriter writer, Func<int> frameSeq)
    {
        _inner = inner;
        _writer = writer;
        _frameSeq = frameSeq;
    }

    public string Name => $"recording({_inner.Name})";

    /// <summary>被装饰的真实后端，录制结束时用它换回来。</summary>
    public IInputBackend Inner => _inner;

    public InputCapabilities Capabilities => _inner.Capabilities;

    public void KeyDown(int virtualKey)
    {
        _inner.KeyDown(virtualKey);
        Record(ReplayActionKind.KeyDown, virtualKey, 0);
    }

    public void KeyUp(int virtualKey)
    {
        _inner.KeyUp(virtualKey);
        Record(ReplayActionKind.KeyUp, virtualKey, 0);
    }

    public void MouseMove(int x, int y)
    {
        _inner.MouseMove(x, y);
        Record(ReplayActionKind.Move, x, y);
    }

    public void MouseDown(InputButton button)
    {
        _inner.MouseDown(button);
        Record(ReplayActionKind.ButtonDown, (int)button, 0);
    }

    public void MouseUp(InputButton button)
    {
        _inner.MouseUp(button);
        Record(ReplayActionKind.ButtonUp, (int)button, 0);
    }

    public void Scroll(int clicks)
    {
        _inner.Scroll(clicks);
        Record(ReplayActionKind.Scroll, clicks, 0);
    }

    /// <summary>释放是兜底路径，不进动作序列：它由“任务结束”触发，不是玩家看到的一步操作。</summary>
    public void ReleaseAll() => _inner.ReleaseAll();

    public void Dispose() => _inner.Dispose();

    private void Record(ReplayActionKind kind, int a, int b)
        => _writer.AppendAction(new RecordedAction(kind, a, b, _frameSeq(), _writer.NowMs()));
}

/// <summary>
/// 回放用“假输入”：不碰系统键鼠，只把动作写进序列。
/// 这是 0-6 的关键——没有它，回放会真的去点屏幕，既危险也没法判“动作序列是否一致”。
/// </summary>
public sealed class FakeInputBackend : IInputBackend
{
    private readonly object _gate = new();
    private readonly List<RecordedAction> _actions = new();
    private readonly Func<int> _frameSeq;
    private long _startedTicks = 0;
    private bool _started;

    private int _x;
    private int _y;
    private readonly HashSet<int> _pressedKeys = new();
    private readonly HashSet<int> _pressedButtons = new();

    public FakeInputBackend(Func<int> frameSeq)
    {
        _frameSeq = frameSeq;
    }

    public string Name => "fake";

    /// <summary>只声明最基础的能力：回放不需要“后台输入”“相对移动”这类花招。</summary>
    public InputCapabilities Capabilities => InputCapabilities.KeyPress | InputCapabilities.AbsoluteMove | InputCapabilities.Click | InputCapabilities.Scroll;

    /// <summary>本次回放捕获到的动作序列（规范化哈希与逐条比对都用它）。</summary>
    public IReadOnlyList<RecordedAction> Actions
    {
        get { lock (_gate) return _actions.ToList(); }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _actions.Clear();
            _pressedKeys.Clear();
            _pressedButtons.Clear();
            _started = false;
            _startedTicks = 0;
        }
    }

    private double NowMs()
    {
        if (!_started)
        {
            _started = true;
            _startedTicks = XingYuan.Core.Diagnostics.Clock.NowTicks();
        }

        return XingYuan.Core.Diagnostics.Clock.TicksToMs(XingYuan.Core.Diagnostics.Clock.NowTicks() - _startedTicks);
    }

    public void KeyDown(int virtualKey)
    {
        lock (_gate)
        {
            _pressedKeys.Add(virtualKey);
            _actions.Add(new RecordedAction(ReplayActionKind.KeyDown, virtualKey, 0, _frameSeq(), NowMs()));
        }
    }

    public void KeyUp(int virtualKey)
    {
        lock (_gate)
        {
            _pressedKeys.Remove(virtualKey);
            _actions.Add(new RecordedAction(ReplayActionKind.KeyUp, virtualKey, 0, _frameSeq(), NowMs()));
        }
    }

    public void MouseMove(int x, int y)
    {
        lock (_gate)
        {
            _x = x;
            _y = y;
            _actions.Add(new RecordedAction(ReplayActionKind.Move, x, y, _frameSeq(), NowMs()));
        }
    }

    public void MouseDown(InputButton button)
    {
        lock (_gate)
        {
            _pressedButtons.Add((int)button);
            _actions.Add(new RecordedAction(ReplayActionKind.ButtonDown, (int)button, 0, _frameSeq(), NowMs()));
        }
    }

    public void MouseUp(InputButton button)
    {
        lock (_gate)
        {
            _pressedButtons.Remove((int)button);
            _actions.Add(new RecordedAction(ReplayActionKind.ButtonUp, (int)button, 0, _frameSeq(), NowMs()));
        }
    }

    public void Scroll(int clicks)
    {
        lock (_gate) _actions.Add(new RecordedAction(ReplayActionKind.Scroll, clicks, 0, _frameSeq(), NowMs()));
    }

    /// <summary>
    /// 回放结束时把“没抬起的键”补一条抬起：真实输入里这是 ReleaseAll 的语义，
    /// 补上才能让“记录的动作”和“真正发出的动作”一一对应（否则序列会少末尾几条）。
    /// </summary>
    public void ReleaseAll()
    {
        lock (_gate)
        {
            foreach (var key in _pressedKeys.ToArray())
            {
                _actions.Add(new RecordedAction(ReplayActionKind.KeyUp, key, 0, _frameSeq(), NowMs()));
            }

            foreach (var button in _pressedButtons.ToArray())
            {
                _actions.Add(new RecordedAction(ReplayActionKind.ButtonUp, button, 0, _frameSeq(), NowMs()));
            }

            _pressedKeys.Clear();
            _pressedButtons.Clear();
        }
    }

    public void Dispose() => ReleaseAll();
}
