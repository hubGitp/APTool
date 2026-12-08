using System;
using System.Collections.Generic;
using System.Linq;

namespace MapApp;

/// <summary>
/// 自定义路线「段卡片」与地图的同一套显示口径（纯逻辑，不碰 WPF，可直接单测）：
/// 详情里收起某一段时，地图上这段折线、编号圈、点位与追踪站点一起隐藏；
/// 点击途经点任何手工点都命中（没写简介的用占位文案，不再弹空卡）。
/// </summary>
public static class CustomSegVisibility
{
    /// <summary>段覆盖的折线号里只要有一条被收起，这张卡片就显示为收起状态。</summary>
    public static bool IsRangeHidden(IReadOnlySet<int>? hidden, int from, int to)
    {
        if (hidden == null || hidden.Count == 0) return false;
        for (int line = Math.Max(0, from); line < to; line++)
            if (hidden.Contains(line)) return true;
        return false;
    }

    /// <summary>收起/展开一段：把 [from, to) 这些折线号整段记进或移出隐藏集合。</summary>
    public static void SetRangeHidden(HashSet<int> hidden, int from, int to, bool hide)
    {
        ArgumentNullException.ThrowIfNull(hidden);
        for (int line = Math.Max(0, from); line < to; line++)
        {
            if (hide) hidden.Add(line);
            else hidden.Remove(line);
        }
    }

    /// <summary>这条折线是否被收起（隐藏集合为空表示全部显示）。</summary>
    public static bool IsLineHidden(IReadOnlySet<int>? hidden, int line) =>
        hidden != null && hidden.Count > 0 && hidden.Contains(line);

    /// <summary>
    /// 只出现在被收起折线上的点位 id；同一点还出现在可见折线上时保留（不跟着隐藏）。
    /// 手工落点（第三维 0）不在点位表里，不参与。
    /// </summary>
    public static HashSet<long> HiddenMarkerIds(CustomRouteScene? scene, IReadOnlySet<int>? hidden)
    {
        var result = new HashSet<long>();
        if (scene?.Lines == null || hidden == null || hidden.Count == 0) return result;
        var visible = new HashSet<long>();
        for (int line = 0; line < scene.Lines.Count; line++)
        {
            bool isHidden = hidden.Contains(line);
            foreach (var v in scene.Lines[line] ?? new List<double[]>())
            {
                if (v == null || v.Length < 3) continue;
                long id = (long)Math.Round(v[2]);
                if (id <= 0) continue;
                (isHidden ? result : visible).Add(id);
            }
        }
        result.ExceptWith(visible);
        return result;
    }

    /// <summary>
    /// 已标记「已探索」的手工落点位置（折线号, 顶点号）。手工点没有本地点位 id，
    /// 完成状态只认路线库里的 marks.counted，不进全图 Collected。
    /// </summary>
    public static HashSet<(int Line, int Index)> CountedSet(CustomRouteScene? scene)
    {
        var set = new HashSet<(int Line, int Index)>();
        if (scene?.Marks == null) return set;
        foreach (var m in scene.Marks)
            if (m.Counted) set.Add((m.Line, m.Index));
        return set;
    }

    /// <summary>某个手工落点是否已标记为已探索（集合为空表示一个都没有）。</summary>
    public static bool IsCounted(IReadOnlySet<(int Line, int Index)>? counted, int line, int index) =>
        counted != null && counted.Count > 0 && counted.Contains((line, index));

    /// <summary>同上，直接查快照里的 marks（不建集合）：逐帧热路径用这个，避免每帧一次 HashSet 分配。</summary>
    public static bool IsCounted(IReadOnlyList<CustomRouteMark>? marks, int line, int index)
    {
        if (marks == null) return false;
        for (int i = 0; i < marks.Count; i++)
        {
            var m = marks[i];
            if (m != null && m.Line == line && m.Index == index) return m.Counted;
        }
        return false;
    }

    /// <summary>
    /// 点击自定义路线途经点的命中：半径内任何一个手工点都算命中（没写简介的点也能点开卡片，
    /// 正文给占位文案），取最近的一个。
    /// </summary>
    public static (int Line, int Index, double X, double Y, string Name, string Desc)? PickClickTarget(
        IReadOnlyList<(int Line, int Index, double X, double Y, string Name, string Desc)> points,
        double mx, double my, double radius, out double distance)
    {
        distance = double.MaxValue;
        (int Line, int Index, double X, double Y, string Name, string Desc)? best = null;
        if (points == null) return null;
        foreach (var p in points)
        {
            double dx = p.X - mx, dy = p.Y - my;
            double d = Math.Sqrt(dx * dx + dy * dy);
            if (d > radius || d >= distance) continue;
            distance = d;
            best = p;
        }
        return best;
    }

    /// <summary>
    /// 到站判定（纯函数，阈值由界面传入内置站点到达的同一常量，这里不另编米数）：距离不超过阈值。
    /// 调用方先做这一步（纯算术），再查 counted——逐帧热路径不再为「已标记」建集合。
    /// </summary>
    public static bool ArrivedWithin(double meters, double arriveMeters) =>
        !double.IsNaN(meters) && arriveMeters > 0 && meters <= arriveMeters;

    /// <summary>
    /// 手工落点的「途经点 N」编号（1 起，按折线号 → 顶点号顺序数），与详情页、地图编号圈同一口径。
    /// 只读场景快照，不查路线库：追踪推进时给某一站取名字不再触发整库深拷贝。
    /// </summary>
    public static int ManualOrdinal(IReadOnlyList<List<double[]>>? lines, int line, int index)
    {
        if (lines == null) return 0;
        int no = 0;
        for (int l = 0; l <= line && l < lines.Count; l++)
        {
            var pts = lines[l];
            if (pts == null) continue;
            for (int i = 0; i < pts.Count; i++)
            {
                var v = pts[i];
                if (v == null || v.Length < 3 || Math.Abs(v[2]) > 1e-4) continue;
                no++;
                if (l == line && i == index) return no;
            }
        }
        return 0;
    }

    /// <summary>某个手工落点是否在当前可见点位表里（收起段、「隐藏已探索」的点不在里面）。</summary>
    public static bool Contains(
        IReadOnlyList<(int Line, int Index, double X, double Y, string Name, string Desc)>? points,
        int line, int index)
    {
        if (points == null) return false;
        for (int i = 0; i < points.Count; i++)
            if (points[i].Line == line && points[i].Index == index) return true;
        return false;
    }
}