using XingYuan.Core.Frames;
using XingYuan.Core.Input;
using XingYuan.Core.Vision;

namespace XingYuan.Core.Tasks;

public sealed partial class TaskContext
{
    public bool ClickFramePixel(FrameMeta expected, double x, double y, CancellationToken ct)
    {
        using var current = TryFrame();
        return IsCurrentFrame(current, expected, ct) && ClickOnFrame(expected, x, y, InputButton.Left, ct);
    }

    public bool DragFramePixel(FrameMeta expected, double x1, double y1, double x2, double y2,
        int steps, int delayMs, CancellationToken ct)
    {
        using var current = TryFrame();
        return IsCurrentFrame(current, expected, ct) && DragOnFrame(expected, x1, y1, x2, y2, steps, delayMs, ct);
    }

    private bool IsCurrentFrame(FrameContext? current, FrameMeta expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return !Pause.IsPaused && Interruption?.IsClosed != true
            && current?.Lease.Meta == expected && expected.ClientRect == Frames.ClientRect;
    }

    private static bool InFrame(FrameMeta meta, double x, double y) =>
        x >= 0 && x <= meta.Width - 1 && y >= 0 && y <= meta.Height - 1;

    private bool ClickOnFrame(FrameMeta meta, double x, double y, InputButton button, CancellationToken ct = default)
    {
        if (InputLease is not { } input || !InFrame(meta, x, y)) return false;
        var point = Coordinates.FrameToScreen(meta, x, y);
        input.Click((int)Math.Round(point.X), (int)Math.Round(point.Y), button, ct);
        return true;
    }

    private bool DragOnFrame(FrameMeta meta, double x1, double y1, double x2, double y2,
        int steps, int delayMs, CancellationToken ct)
    {
        if (InputLease is not { } input || !InFrame(meta, x1, y1) || !InFrame(meta, x2, y2)) return false;
        var a = Coordinates.FrameToScreen(meta, x1, y1);
        var b = Coordinates.FrameToScreen(meta, x2, y2);
        input.Drag((int)Math.Round(a.X), (int)Math.Round(a.Y), (int)Math.Round(b.X), (int)Math.Round(b.Y),
            steps, delayMs, ct);
        return true;
    }
}
