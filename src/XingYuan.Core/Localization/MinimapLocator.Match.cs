using System.Diagnostics;
using XingYuan.Core.Vision;

namespace XingYuan.Core.Localization;

/// <summary>匹配内核：粗搜 → 1px 精修 → 次峰分离。与主文件同属一个 partial 类，拆分只为守住单文件行数红线。</summary>
public sealed partial class MinimapLocator
{

    private (Peak Peak, Peak Second, int Candidates) Search(ReadOnlySpan<byte> roi, double roiMean, double roiStd, double patchPx, Vec2? seed, SearchBudget budget)
    {
        var half = patchPx * 0.5;
        var globalMinU = half;
        var globalMaxU = _basemap.Width - half;
        var globalMinV = half;
        var globalMaxV = _basemap.Height - half;
        if (globalMaxU < globalMinU) { globalMinU = globalMaxU = _basemap.Width * 0.5; }
        if (globalMaxV < globalMinV) { globalMinV = globalMaxV = _basemap.Height * 0.5; }

        var step = Math.Max(1, _options.CoarseStep);
        var separation = Math.Max(1.0, patchPx / 3.0);
        var state = default(ScanState);

        if (seed is { } s)
        {
            var minU = Math.Max(globalMinU, s.X - _options.LocalWindow);
            var maxU = Math.Min(globalMaxU, s.X + _options.LocalWindow);
            var minV = Math.Max(globalMinV, s.Y - _options.LocalWindow);
            var maxV = Math.Min(globalMaxV, s.Y + _options.LocalWindow);
            Scan(roi, roiMean, roiStd, patchPx, minU, maxU, minV, maxV, step, separation, ref state, budget);
            RefineBest(roi, roiMean, roiStd, patchPx, minU, maxU, minV, maxV, step, separation, ref state, budget);
            if (state.Peak.Score >= _options.MinScore)
            {
                return (state.Peak, state.Second, state.Candidates);
            }

            // 记忆窗口里没有像样的峰：人物可能刚被传送/瞬移，回全局重搜，不拿低分结果充数。
            state = default;
        }

        // 大底图先扩大粗搜步长，给末尾的像素级复核预留预算。
        var area = (globalMaxU - globalMinU) * (globalMaxV - globalMinV);
        step = Math.Max(step, (int)Math.Ceiling(Math.Sqrt(area / 9000)));
        Scan(roi, roiMean, roiStd, patchPx, globalMinU, globalMaxU, globalMinV, globalMaxV, step, separation, ref state, budget);
        RefineBest(roi, roiMean, roiStd, patchPx, globalMinU, globalMaxU, globalMinV, globalMaxV, step, separation, ref state, budget);
        return (state.Peak, state.Second, state.Candidates);
    }

    /// <summary>
    /// 1px 精修。先修最强候选；粗步长（默认 8px）会漏掉 1-2px 的真位置，
    /// 修完还不够格就把次强候选也修一遍，避免把「差半格」误判成低置信。
    /// </summary>
    private void RefineBest(ReadOnlySpan<byte> roi, double roiMean, double roiStd, double patchPx, double minU, double maxU, double minV, double maxV, int step, double separation, ref ScanState state, SearchBudget budget)
    {
        if (state.Candidates == 0 || budget.Expired) return;

        var peak = state.Peak;
        RefineAt(roi, roiMean, roiStd, patchPx, minU, maxU, minV, maxV, step, separation, peak.U, peak.V, ref state, budget);
        if (state.Peak.Score >= _options.MinScore) return;

        var second = state.Second;
        if (second.Score <= 0 || Distance(second.U, second.V, state.Peak) < separation) return;
        RefineAt(roi, roiMean, roiStd, patchPx, minU, maxU, minV, maxV, step, separation, second.U, second.V, ref state, budget);
    }

    private void RefineAt(ReadOnlySpan<byte> roi, double roiMean, double roiStd, double patchPx, double minU, double maxU, double minV, double maxV, int step, double separation, double centerU, double centerV, ref ScanState state, SearchBudget budget)
    {
        Scan(roi, roiMean, roiStd, patchPx,
            Math.Max(minU, centerU - step), Math.Min(maxU, centerU + step),
            Math.Max(minV, centerV - step), Math.Min(maxV, centerV + step),
            Math.Max(1, step / 8), separation, ref state, budget);
        var peak = state.Peak;
        if (step >= 16 && !budget.Expired)
            Scan(roi, roiMean, roiStd, patchPx, Math.Max(minU, peak.U - 6), Math.Min(maxU, peak.U + 6),
                Math.Max(minV, peak.V - 6), Math.Min(maxV, peak.V + 6), 1, separation, ref state, budget);
    }
    private struct ScanState
    {
        public Peak Peak;
        public Peak Second;
        public int Candidates;
    }

    private void Scan(
        ReadOnlySpan<byte> roi,
        double roiMean,
        double roiStd,
        double patchPx,
        double u0,
        double u1,
        double v0,
        double v1,
        int stride,
        double separation,
        ref ScanState state, SearchBudget budget)
    {
        Span<byte> patch = stackalloc byte[SceneAnchorSet.GridWidth * SceneAnchorSet.GridHeight];
        for (var v = v0; v <= v1; v += stride)
        {
            for (var u = u0; u <= u1; u += stride)
            {
                if ((state.Candidates & 63) == 0 && budget.Expired) return;
                BasemapGrid.SampleInto(_basemap, u, v, patchPx, patchPx, _calibration.RotationDegrees, patch);
                var score = Zncc(roi, roiMean, roiStd, patch);
                state.Candidates++;
                if (score > state.Peak.Score)
                {
                    if (Distance(u, v, state.Peak) >= separation)
                    {
                        state.Second = state.Peak;
                    }

                    state.Peak = new Peak(score, u, v);
                }
                else if (score > state.Second.Score && Distance(u, v, state.Peak) >= separation)
                {
                    state.Second = new Peak(score, u, v);
                }
            }
        }
    }

    private static double Distance(double u, double v, Peak peak)
        => double.IsNegativeInfinity(peak.Score) ? double.PositiveInfinity : Math.Sqrt((u - peak.U) * (u - peak.U) + (v - peak.V) * (v - peak.V));
    private static double Zncc(ReadOnlySpan<byte> a, double meanA, double stdA, ReadOnlySpan<byte> b)
        => Zncc(a, meanA, stdA, b, double.NaN, double.NaN);

    private static double Zncc(ReadOnlySpan<byte> a, double meanA, double stdA, ReadOnlySpan<byte> b, double meanB, double stdB)
    {
        if (stdA < 1e-6) return 0;
        if (double.IsNaN(meanB))
        {
            double sum = 0;
            double sumSquares = 0;
            for (var i = 0; i < b.Length; i++)
            {
                sum += b[i];
                sumSquares += b[i] * b[i];
            }

            meanB = sum / b.Length;
            var variance = Math.Max(0, sumSquares / b.Length - meanB * meanB);
            stdB = Math.Sqrt(variance);
        }

        if (stdB < 1e-6) return 0;

        double dot = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += (a[i] - meanA) * (b[i] - meanB);
        }

        return dot / (a.Length * stdA * stdB);
    }

    private static (double Mean, double Std) MeanStd(ReadOnlySpan<byte> values)
    {
        if (values.Length == 0) return (0, 0);
        double sum = 0;
        double sumSquares = 0;
        foreach (var value in values)
        {
            sum += value;
            sumSquares += value * value;
        }

        var mean = sum / values.Length;
        return (mean, Math.Sqrt(Math.Max(0, sumSquares / values.Length - mean * mean)));
    }

    private readonly record struct SearchBudget(Stopwatch Watch, int Milliseconds, CancellationToken Token)
    {
        public bool Expired => Token.IsCancellationRequested || Watch.ElapsedMilliseconds >= Milliseconds;
    }

    private readonly record struct Peak(double Score, double U, double V);
}
