namespace XingYuan.Core.Framework;
public sealed record Frame(long Sequence, DateTimeOffset Timestamp, int Width, int Height, int Stride, byte[] Bgra)
{
    /// <summary>底层缓冲租约；带池化缓冲的采集源会设置它，用完必须调用 <see cref="Return"/> 归还。</summary>
    public IDisposable? Lease { get; init; }

    /// <summary>把底层缓冲归还给采集源（幂等，普通帧无租约时为空操作）。</summary>
    public void Return() => Lease?.Dispose();

    public void Validate()
    {
        if (Width <= 0 || Height <= 0 || Width > 16384 || Height > 16384 || Stride < checked(Width * 4) || (long)Stride * Height != Bgra.Length || Bgra.Length > 128 * 1024 * 1024) throw new InvalidDataException("frame_geometry");
    }
}
public enum CaptureFailure { WindowNotFound, Minimized, WgcUnsupported, CaptureBlack, GeometryChanged, Timeout, BackendError }
public sealed class CaptureException(CaptureFailure failure, string detail = "", Exception? inner = null) : Exception($"{failure}: {detail}", inner)
{ public CaptureFailure Failure { get; } = failure; }
public interface IFrameSource : IDisposable
{ Task<Frame> GetFrameAsync(CancellationToken ct = default); }
public sealed class FakeFrameSource : IFrameSource
{
    private long sequence;
    public Task<Frame> GetFrameAsync(CancellationToken ct = default)
    { ct.ThrowIfCancellationRequested(); return Task.FromResult(new Frame(++sequence, DateTimeOffset.UtcNow, 2, 2, 8, Enumerable.Repeat((byte)127,16).ToArray())); }
    public void Dispose() { }
}
public sealed class CaptureCoordinator(Func<IFrameSource> primary, Func<IFrameSource> fallback) : IFrameSource
{
    private IFrameSource? source;
    public bool UsingFallback { get; private set; }
    public List<CaptureFailure> Failures { get; } = [];
    public async Task<Frame> GetFrameAsync(CancellationToken ct = default)
    {
        try { source ??= primary(); return await ValidFrame(ct); }
        catch (CaptureException ex) when (!UsingFallback && ex.Failure is not (CaptureFailure.Minimized or CaptureFailure.WindowNotFound))
        {
            Failures.Add(ex.Failure); source?.Dispose(); source = null; UsingFallback = true;
            try { source = fallback(); return await ValidFrame(ct); }
            catch (CaptureException second) { Failures.Add(second.Failure); throw; }
        }
        catch (CaptureException ex) { Failures.Add(ex.Failure); throw; }
    }
    private async Task<Frame> ValidFrame(CancellationToken ct)
    {
        var frame = await source!.GetFrameAsync(ct);
        try
        {
            frame.Validate();
            if (DateTimeOffset.UtcNow - frame.Timestamp > TimeSpan.FromSeconds(1)) throw new CaptureException(CaptureFailure.Timeout);
            if (!frame.Bgra.Where((_,i) => i % 4 != 3).Any(b => b != 0)) throw new CaptureException(CaptureFailure.CaptureBlack);
            return frame;
        }
        catch { frame.Return(); throw; }
    }
    public void Dispose() => source?.Dispose();
}
public interface IInputBackend : IDisposable
{
    void KeyPress(ushort scanCode);
    void KeyPress(ushort scanCode, bool extended) => KeyPress(scanCode);
    void Click(int screenX, int screenY);
    void ReleaseAll();
}
public sealed class FakeInputBackend : IInputBackend
{
    public List<string> Actions { get; } = [];
    public void KeyPress(ushort scanCode) { lock(Actions) Actions.Add($"key:{scanCode}"); }
    public void KeyPress(ushort scanCode, bool extended)
    { if(!extended) { KeyPress(scanCode); return; } lock(Actions) Actions.Add($"key:{scanCode}:extended"); }
    public void Click(int x, int y) { lock(Actions) Actions.Add($"click:{x},{y}"); }
    public void ReleaseAll() { lock(Actions) Actions.Add("release"); }
    public void Dispose() => ReleaseAll();
}
public sealed class InputArbiter(IInputBackend backend)
{
    private readonly SemaphoreSlim gate = new(1);
    public async Task<Lease> AcquireAsync(CancellationToken ct = default)
    { await gate.WaitAsync(ct); return new Lease(backend, gate, ct); }
    public sealed class Lease : IDisposable
    {
        private readonly IInputBackend backend;
        private readonly SemaphoreSlim gate;
        private readonly object sync = new();
        private CancellationTokenRegistration registration;
        private bool disposed;
        internal Lease(IInputBackend backend, SemaphoreSlim gate, CancellationToken ct)
        { this.backend=backend; this.gate=gate; registration=ct.Register(Dispose); }
        public void Execute(Action<IInputBackend> action)
        { lock(sync) { ObjectDisposedException.ThrowIf(disposed,this); try { action(backend); } catch { backend.ReleaseAll(); throw; } } }
        public void ReleaseAll() { lock(sync) { if(!disposed) backend.ReleaseAll(); } }
        public void Dispose()
        {
            lock(sync) { if(disposed) return; disposed=true; try { backend.ReleaseAll(); } finally { gate.Release(); } }
            registration.Unregister();
        }
    }
}
public sealed class ForegroundGuard(Func<bool> isForeground)
{
    public bool Check(InputArbiter.Lease lease) { if(isForeground()) return true; lease.ReleaseAll(); return false; }
}
public sealed class TaskStateMachine
{
    public TaskState State { get; private set; } = TaskState.Idle;
    public void Move(TaskState next)
    {
        bool allowed = (State,next) switch
        {
            (_,TaskState.Disconnected) => true,
            (TaskState.Idle or TaskState.Completed or TaskState.Cancelled or TaskState.Failed,TaskState.Starting) => true,
            (TaskState.Starting,TaskState.Running or TaskState.Failed or TaskState.Stopping) => true,
            (TaskState.Running,TaskState.Paused or TaskState.Completed or TaskState.Failed or TaskState.Stopping) => true,
            (TaskState.Paused,TaskState.Running or TaskState.Stopping or TaskState.Failed) => true,
            (TaskState.Stopping,TaskState.Cancelled or TaskState.Failed) => true,
            _ => false
        };
        if(!allowed) throw new InvalidOperationException($"invalid_transition:{State}->{next}"); State=next;
    }
}
