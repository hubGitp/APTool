namespace XingYuan.Core.Input;

public enum InputButton
{
    Left = 0,
    Right = 1,
    Middle = 2,
}

/// <summary>输入后端能力声明：后台模式做不到的东西必须显式说出来，不能静默失败。</summary>
[Flags]
public enum InputCapabilities
{
    None = 0,
    KeyPress = 1,
    AbsoluteMove = 2,
    RelativeMove = 4,
    Click = 8,
    Scroll = 16,
    /// <summary>能在游戏不前台时输入（PostMessage 类后端）。</summary>
    Background = 32,
}

public interface IInputBackend : IDisposable
{
    string Name { get; }
    InputCapabilities Capabilities { get; }

    /// <summary>按下/抬起成对操作，异常路径必须能靠 ReleaseAll 兜住。</summary>
    void KeyDown(int virtualKey);
    void KeyUp(int virtualKey);
    void MouseMove(int x, int y);
    void MouseDown(InputButton button);
    void MouseUp(InputButton button);
    void Scroll(int clicks);
    /// <summary>释放所有按下的键与鼠标键。Worker 退出、任务取消、崩溃兜底都会调用。</summary>
    void ReleaseAll();
}

/// <summary>虚拟键码常量（只列框架用到的）。</summary>
public static class Keys
{
    public const int F9 = 0x78;
    public const int F10 = 0x79;
    public const int Escape = 0x1B;
    public const int Space = 0x20;
    public const int Enter = 0x0D;
    public const int W = 0x57;
    public const int A = 0x41;
    public const int S = 0x53;
    public const int D = 0x44;
    public const int F = 0x46;
    public const int Q = 0x51;
    public const int E = 0x45;
    public const int R = 0x52;
    public const int M = 0x4D;
    public const int Tab = 0x09;
}

/// <summary>
/// 输入租约：同一时刻只允许一个任务驱动键鼠。任务异常退出时宿主负责 ReleaseAll。
/// </summary>
public sealed class InputLease : IDisposable
{
    private readonly InputArbiter _owner;
    private readonly IInputBackend _backend;
    private int _disposed;

    internal InputLease(InputArbiter owner, IInputBackend backend, string taskId)
    {
        _owner = owner;
        _backend = backend;
        TaskId = taskId;
    }

    public string TaskId { get; }

    public IInputBackend Backend => _backend;

    public void KeyPress(int virtualKey, int holdMs = 30)
    {
        _owner.Guard();
        _backend.KeyDown(virtualKey);
        Thread.Sleep(Math.Max(1, holdMs));
        _backend.KeyUp(virtualKey);
    }

    public void Click(int x, int y, InputButton button = InputButton.Left, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _owner.Guard();
        _backend.MouseMove(x, y);
        if (ct.WaitHandle.WaitOne(15)) ct.ThrowIfCancellationRequested();
        _owner.Guard();
        _backend.MouseDown(button);
        try { Thread.Sleep(25); }
        finally { _backend.MouseUp(button); }
    }

    /// <summary>
    /// 拖拽：每步 <c>MouseMove</c> 前都过 <see cref="InputArbiter.Guard"/>（失焦/几何变化即抛），
    /// <c>finally</c> 保证 <c>MouseUp</c> —— 中断、取消、异常三条路径都不许把鼠标键按在屏幕上。
    /// </summary>
    public void Drag(
        int x1, int y1, int x2, int y2, int steps = 8, int stepDelayMs = 16,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        steps = Math.Max(InputDragLimits.MinSteps, steps);
        stepDelayMs = Math.Max(InputDragLimits.MinStepDelayMs, stepDelayMs);

        _owner.Guard();
        _backend.MouseMove(x1, y1);
        if (ct.WaitHandle.WaitOne(stepDelayMs)) ct.ThrowIfCancellationRequested();
        ct.ThrowIfCancellationRequested();
        _owner.Guard();
        _backend.MouseDown(InputButton.Left);
        try
        {
            for (var i = 1; i <= steps; i++)
            {
                if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
                _owner.Guard();
                _backend.MouseMove(
                    x1 + (int)Math.Round((x2 - x1) * (double)i / steps),
                    y1 + (int)Math.Round((y2 - y1) * (double)i / steps));
                Thread.Sleep(stepDelayMs);
            }
        }
        finally
        {
            // 第二道兜底在租约 Dispose 的 ReleaseAll，这里必须先抬，别指望兜底。
            _backend.MouseUp(InputButton.Left);
        }
    }

    /// <summary>滚轮（缩放地图）：clicks &gt; 0 向前滚，&lt; 0 向后滚。</summary>
    public void Scroll(int clicks)
    {
        if (clicks == 0) return;
        _owner.Guard();
        _backend.Scroll(clicks);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            _backend.ReleaseAll();
        }
        finally
        {
            _owner.Return();
        }
    }
}

public sealed class InputArbiter : IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private IInputBackend _backend;
    private readonly object _swapGate = new();
    private readonly IInputBackend _original;

    public InputArbiter(IInputBackend backend)
    {
        _backend = backend;
        _original = backend;
    }

    public IInputBackend Backend => _backend;

    /// <summary>构造时给的那个真实后端：兜底还原时的目标。</summary>
    public IInputBackend Original => _original;

    /// <summary>
    /// 换成另一个后端（录制时包一层、回放时换假后端）。要求当前没有活跃租约：
    /// 任务正按着键的时候换后端，抬键会抬到另一个后端上，真实输入就卡住了。
    /// 返回 false 表示忙，调用方不得强行替换。
    /// </summary>
    public bool TryReplaceBackend(IInputBackend next, out IInputBackend? previous)
    {
        previous = null;
        lock (_swapGate)
        {
            if (IsBusy) return false;
            previous = _backend;
            _backend = next;
            return true;
        }
    }

    /// <summary>
    /// 还原「自己装上去的后端」。方向与前向替换相反：前向替换要征求租约同意（任务正按着键时换后端，
    /// 抬键会抬到另一个后端上），而换回来的是我们亲手装上去的那个，租约也是在它上面发的，
    /// 收回它不需要租约点头。
    ///
    /// 只认「当前后端仍是我装的那个」：不是就返回 false 且不改动任何东西。
    /// 旧租约继续用它已经拿到的那个对象，不会被换到别的后端上。
    /// </summary>
    public bool TryRestoreBackend(IInputBackend installed, IInputBackend original)
    {
        ArgumentNullException.ThrowIfNull(installed);
        ArgumentNullException.ThrowIfNull(original);
        lock (_swapGate)
        {
            if (!ReferenceEquals(_backend, installed)) return false;
            _backend = original;
            return true;
        }
    }

    /// <summary>
    /// 每次发键/点击前的守门函数：目标窗口是否仍在前台、客户区几何是否没变。
    /// Worker 负责注入具体实现；返回 false 时抛 <see cref="InputBlockedException"/>，
    /// 任务按“需要恢复”失败，而不是把点击打到别的窗口。
    /// </summary>
    public Func<(bool Ok, string Reason)>? Preflight { get; set; }

    private int _fenceDepth;

    /// <summary>
    /// 并行分支里禁止发键：两个分支同时抢同一租约、交错按键，游戏侧收到的序列是乱的（评审 P2-2）。
    /// 运行器在执行 <c>ParallelNode</c> 期间把这里围起来，任何输入尝试都会明确失败，
    /// 而不是悄悄生效——并行分支只允许识别/等待/查询。
    /// </summary>
    public void FenceInput() => Interlocked.Increment(ref _fenceDepth);

    public void UnfenceInput() => Interlocked.Decrement(ref _fenceDepth);

    public bool IsFenced => Volatile.Read(ref _fenceDepth) > 0;

    internal void Guard()
    {
        if (IsFenced) throw new InputBlockedException("parallel-input");
        if (Preflight is null) return;
        var (ok, reason) = Preflight();
        if (!ok) throw new InputBlockedException(reason);
    }

    /// <summary>等租约；超时返回 null，调用方不得重试空转（应该报告“被其他任务占用”）。</summary>
    public InputLease? Acquire(string taskId, TimeSpan timeout)
    {
        if (!_semaphore.Wait(timeout)) return null;
        return new InputLease(this, _backend, taskId);
    }

    internal void Return() => _semaphore.Release();

    public bool IsBusy => _semaphore.CurrentCount == 0;

    /// <summary>不销毁后端，只把当前按下的键与鼠标全部抬起（停止任务时用）。</summary>
    public void ReleaseAllInputs() => _backend.ReleaseAll();

    public void Dispose()
    {
        _backend.ReleaseAll();
        _semaphore.Dispose();
    }
}

/// <summary>输入被守门拦截（目标窗口不在前台 / 客户区变化）。任务应视为“需要恢复”。</summary>
public sealed class InputBlockedException : Exception
{
    public InputBlockedException(string reason) : base($"input blocked: {reason}") => Reason = reason;

    public string Reason { get; }
}
/// <summary>
/// 拖拽的参数下限（不变式 23）：位移过小或过快会被游戏当成“点击”，
/// 把地图点开别的东西。下限不可由任务参数调低，只能调高。
/// </summary>
public static class InputDragLimits
{
    public const int MinSteps = 4;
    public const int MinStepDelayMs = 8;
}
