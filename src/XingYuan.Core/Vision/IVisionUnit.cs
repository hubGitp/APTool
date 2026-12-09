using System.Collections.Concurrent;
using XingYuan.Core.Frames;

namespace XingYuan.Core.Vision;

/// <summary>ROI 引用 1920×1080 参考坐标系下的区域，任何分辨率都先归一化再算。</summary>
public sealed record Roi(string Name, RectI ReferenceBounds)
{
    public const int ReferenceWidth = 1920;
    public const int ReferenceHeight = 1080;

    /// <summary>把参考坐标 ROI 映射到实际帧上（等比缩放 + 居中留边由采集层保证一致）。</summary>
    public RectI Project(FrameMeta meta)
    {
        var sx = meta.Width / (double)ReferenceWidth;
        var sy = meta.Height / (double)ReferenceHeight;
        return new RectI(
            (int)Math.Round(ReferenceBounds.X * sx),
            (int)Math.Round(ReferenceBounds.Y * sy),
            Math.Max(1, (int)Math.Round(ReferenceBounds.Width * sx)),
            Math.Max(1, (int)Math.Round(ReferenceBounds.Height * sy)));
    }
}

public readonly record struct AnalysisResult(bool Ok, double Confidence, string? Text = null, string? Reason = null)
{
    public static AnalysisResult Miss(string reason) => new(false, 0, null, reason);
    public static AnalysisResult Hit(double confidence = 1.0, string? text = null) => new(true, confidence, text);
}

/// <summary>
/// 一个可独立回放的识别单元：输入一帧 + 自己的 ROI，输出结论。
/// 所有识别都做成这种纯函数，回放测试才能不依赖实时采集。
/// </summary>
public interface IVisionUnit
{
    string Id { get; }
    Roi Roi { get; }
    AnalysisResult Analyze(FrameBuffer frame);
}

/// <summary>
/// 一帧的识别上下文：同一帧被多个任务查询时只算一次，避免重复 OCR / 模板匹配。
/// </summary>
public sealed class FrameContext : IDisposable
{
    // key 用元组而不是 $"{unit.Id}#{Sequence}" 拼串：识别是每帧热路径，拼串就是每帧一次分配。
    private readonly ConcurrentDictionary<(string Unit, long Sequence), AnalysisResult> _cache = new();

    public FrameContext(FrameLease lease)
    {
        Lease = lease;
    }

    public FrameLease Lease { get; }

    public int Sequence => Lease.Meta.Sequence;

    public AnalysisResult Analyze(IVisionUnit unit)
    {
        if (Lease.Buffer is null) return AnalysisResult.Miss("no-frame");

        var key = (Unit: unit.Id, Sequence: Sequence);
        return _cache.GetOrAdd(key, _ => unit.Analyze(Lease.Buffer));
    }

    /// <summary>同一帧内多次调用共享结论；帧一变就换上下文。</summary>
    public void ForgetFrame()
    {
        if (_cache.Count > 0) _cache.Clear();
    }

    public void Dispose() => Lease.Dispose();
}

// ── 占位实现：Phase 0 只验证管线，识别能力在 Phase 1 接入 OpenCvSharp / ONNX ──

/// <summary>亮度/方差统计。用于“黑屏/加载中/过暗”这类帧健康检查，不依赖 OpenCV。</summary>
public sealed class BrightnessUnit : IVisionUnit
{
    public BrightnessUnit(string id, Roi roi)
    {
        Id = id;
        Roi = roi;
    }

    public string Id { get; }
    public Roi Roi { get; }

    public AnalysisResult Analyze(FrameBuffer frame)
    {
        var meta = frame.Meta;
        var area = Roi.Project(meta).Intersect(new RectI(0, 0, meta.Width, meta.Height));
        if (area.IsEmpty) return AnalysisResult.Miss("roi-out-of-frame");

        var span = frame.Span;
        var bpp = meta.BytesPerPixel;
        var stride = meta.Stride;
        // 采样步长：全屏健康检查只取约 2 万个点，避免每次 200 万像素的整帧扫描（那是识别热路径）。
        var step = Math.Max(1, (int)Math.Sqrt(area.Width * (double)area.Height / 20000.0));
        double sum = 0;
        long count = 0;

        for (var y = area.Y; y < area.Bottom; y += step)
        {
            var row = y * stride;
            for (var x = area.X; x < area.Right; x += step)
            {
                var offset = row + x * bpp;
                if (offset + bpp - 1 >= span.Length) continue;
                sum += span[offset + 1]; // 绿色通道近似亮度
                count++;
            }
        }

        if (count == 0) return AnalysisResult.Miss("roi-empty");
        return AnalysisResult.Hit(sum / count / 255.0);
    }
}

/// <summary>帧健康检查：黑屏、纯色加载页、尺寸异常时，任务必须先停手。</summary>
public sealed class FrameHealth
{
    public static bool IsUsable(FrameContext ctx, out string reason)
    {
        var meta = ctx.Lease.Meta;
        if (meta.Width < 640 || meta.Height < 360)
        {
            reason = $"frame-too-small {meta.Width}x{meta.Height}";
            return false;
        }

        var unit = new BrightnessUnit("health.full", new Roi("health.full", new RectI(0, 0, Roi.ReferenceWidth, Roi.ReferenceHeight)));
        var result = unit.Analyze(ctx.Lease.Buffer);
        if (result.Confidence < 0.02)
        {
            reason = "frame-black";
            return false;
        }

        reason = "ok";
        return true;
    }
}
