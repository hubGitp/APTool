using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace MapApp;

/// <summary>
/// 路线追踪的一「站」：有本地点位 id 的点用正 id；折线里的手工落点（顶点 id=0）没有点位表条目，
/// 用按 (路段, 折线, 顶点) 编出来的合成负 id。
/// </summary>
public sealed class RouteTrackStop
{
    public long Id { get; init; }
    public double X { get; init; }
    public double Y { get; init; }
    public string Name { get; init; } = "";
    public bool Manual { get; init; }

    /// <summary>转成追踪用的点位视图：Cat=-1 不代表任何分类，IsMarkerDone 恒为 false。</summary>
    public MapMarker ToMarker() => new() { Id = Id, X = X, Y = Y, Cat = -1, Name = Name };
}

/// <summary>路线站点序列的纯函数（不碰 WPF，可直接单测）：段顺序 + 折线顶点，手工落点插成独立站。</summary>
public static class RouteTrackStopBuilder
{
    private const int LineSpan = 1000;    // 每条折线预留的手工点编号
    private const int SegSpan = 100000;   // 每个路段预留的折线编号

    /// <summary>
    /// 手工落点的合成 id：负数，与真实点位 id 不会冲突，重启后能按同一算法还原。
    /// 位宽：每条折线预留 <see cref="LineSpan"/>（1000）个手工点、每张图预留
    /// <see cref="SegSpan"/>/<see cref="LineSpan"/>（100）条折线；越界的话 id 会串到别的顶点上，
    /// 所以 Debug 下直接断言（Release 由编辑/导入端保证每段点数远小于 1000）。
    /// </summary>
    public static long ManualId(int seg, int line, int index)
    {
        Debug.Assert(index >= 0 && index < LineSpan, "一条折线的手工落点超过 1000 个，合成 id 会串位");
        Debug.Assert(line >= 0 && line < SegSpan / LineSpan, "折线数超过 100 条，合成 id 会串位");
        return -((long)seg * SegSpan + line * LineSpan + index + 1);
    }

    /// <summary>纯算术解码：任何负数都能解出一组 (段, 折线, 顶点)，不保证那是个手工点。</summary>
    public static bool TryDecodeManual(long id, out int seg, out int line, out int index)
    {
        seg = line = index = 0;
        if (id >= 0) return false;
        long v = -id - 1;
        seg = (int)(v / SegSpan);
        line = (int)(v % SegSpan / LineSpan);
        index = (int)(v % LineSpan);
        return true;
    }

    /// <summary>
    /// 解码并校验该顶点确实是手工落点（顶点 id 必须是 0）：convert.py 会产出负 markerId 的出口点，
    /// 单靠「负数」解码会把它认成某个手工点，导致 counted / 站名张冠李戴。
    /// </summary>
    public static bool TryDecodeManual(IReadOnlyList<RouteSeg>? segs, long id,
        out int seg, out int line, out int index)
    {
        if (!TryDecodeManual(id, out seg, out line, out index)) return false;
        if (segs == null || seg < 0 || seg >= segs.Count) return false;
        var lines = segs[seg]?.Lines;
        if (lines == null || line < 0 || line >= lines.Count) return false;
        var pts = lines[line];
        if (pts == null || index < 0 || index >= pts.Count) return false;
        var v = pts[index];
        return v != null && v.Length >= 3 && Math.Abs(v[2]) < 1e-4;
    }

    /// <summary>
    /// segs：当前地图的路段；isVisible：地区是否展开（null = 全部展开）；
    /// custom：只有自定义路线才在折线里找手工落点，预设路线仍只按 seg.Order 走；
    /// isLineHidden：自定义路线详情里被收起的折线（null = 一条都没收起），这些折线不再进站序。
    /// 折线里没有、只出现在 Order 里的点（单点段 / 素素串的 solos）补在段末。
    /// </summary>
    public static List<RouteTrackStop> Build(IReadOnlyList<RouteSeg> segs, Func<RouteSeg, bool>? isVisible, bool custom,
        Func<int, bool>? isLineHidden = null)
    {
        var list = new List<RouteTrackStop>();
        if (segs == null) return list;
        var seen = new HashSet<long>();
        for (int segIndex = 0; segIndex < segs.Count; segIndex++)
        {
            var seg = segs[segIndex];
            if (seg == null) continue;
            if (isVisible != null && !isVisible(seg)) continue;

            // 只出现在收起折线上的点位：折线里不取，段末按 Order 补点时也不再补回来
            var hiddenOnly = new HashSet<long>();
            if (custom && seg.Lines != null)
            {
                var onVisible = new HashSet<long>();
                for (int line = 0; line < seg.Lines.Count; line++)
                {
                    bool hidden = isLineHidden != null && isLineHidden(line);
                    var pts = seg.Lines[line];
                    if (pts == null) continue;
                    for (int i = 0; i < pts.Count; i++)
                    {
                        var v = pts[i];
                        if (v == null || v.Length < 3) continue;
                        bool manual = Math.Abs(v[2]) < 0.0001;
                        long id = manual ? ManualId(segIndex, line, i) : (long)Math.Round(v[2]);
                        if (hidden)
                        {
                            if (!manual) hiddenOnly.Add(id);
                            continue;
                        }
                        if (!manual) onVisible.Add(id);
                        if (!seen.Add(id)) continue;
                        list.Add(new RouteTrackStop
                        {
                            Id = id, X = v[0], Y = v[1], Manual = manual,
                        });
                    }
                }
                hiddenOnly.ExceptWith(onVisible);
            }
            if (seg.Order == null) continue;
            foreach (var id in seg.Order)
                if (!hiddenOnly.Contains(id) && seen.Add(id))
                    list.Add(new RouteTrackStop { Id = id });
        }
        return list;
    }

    /// <summary>
    /// 能不能把上次的追踪目标接着用（纯函数）：该 id 还在站序里、且这一站没完成。
    /// 手工落点的 counted 由调用方并进 done（见界面里的 RouteStopDone），已打勾的点不会恢复成目标。
    /// </summary>
    public static bool CanResume(IReadOnlyList<long>? order, IReadOnlyList<bool> done, long id)
    {
        if (order == null) return false;
        for (int i = 0; i < order.Count && i < done.Count; i++)
            if (order[i] == id) return !done[i];
        return false;
    }

    /// <summary>
    /// 整条路线的折线是否全部被收起（站序因此为空）：至少有一条折线，且每条非空折线都命中 isLineHidden。
    /// 全部收起只是显示偏好，不能当成「点位都做完了」去结束追踪。
    /// </summary>
    public static bool AllLinesHidden(IReadOnlyList<List<double[]>>? lines, Func<int, bool>? isLineHidden)
    {
        if (lines == null || lines.Count == 0 || isLineHidden == null) return false;
        bool any = false;
        for (int line = 0; line < lines.Count; line++)
        {
            var pts = lines[line];
            if (pts == null || pts.Count == 0) continue;
            any = true;
            if (!isLineHidden(line)) return false;
        }
        return any;
    }

    /// <summary>
    /// 选下一站（纯函数）：按站序排除 skipId 与已完成站，取前 limit 个未完成站做候选。
    /// strictOrder=true（自定义路线）直接取顺序第一个；否则在候选里取离玩家最近的一个
    /// （distance 与 order 下标对齐，NaN 表示没有玩家位置）。返回站序下标，-1 表示没有可追踪的站。
    /// </summary>
    public static int PickNext(IReadOnlyList<long>? order, IReadOnlyList<bool> done, long? skipId, bool strictOrder,
        IReadOnlyList<double>? distance, int limit = 5)
    {
        if (order == null || order.Count == 0) return -1;
        var candidates = new List<int>();
        for (int i = 0; i < order.Count && candidates.Count < Math.Max(1, limit); i++)
        {
            if (i < done.Count && done[i]) continue;
            if (skipId is long skip && order[i] == skip) continue;
            candidates.Add(i);
        }
        if (candidates.Count == 0) return -1;
        if (strictOrder || distance == null) return candidates[0];
        // 距离未知（NaN）的候选不参与「最近」比较，与原来的 MaxValue 口径一致
        double Dist(int i) => i < distance.Count && !double.IsNaN(distance[i]) ? distance[i] : double.MaxValue;
        int best = candidates[0];
        double bestDist = Dist(best);
        for (int k = 1; k < candidates.Count; k++)
        {
            double d = Dist(candidates[k]);
            if (d >= bestDist) continue;
            best = candidates[k];
            bestDist = d;
        }
        return best;
    }
}