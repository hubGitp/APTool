using System;
using System.Collections.Generic;
using System.Linq;

namespace MapApp;

/// <summary>编辑态里的一个点：地图坐标 + 绑定的点位数（途经点 id 为 0）。</summary>
public sealed class RouteEditPoint
{
    public double X { get; set; }
    public double Y { get; set; }
    public long Id { get; set; }
    public string Name { get; set; } = "";
    /// <summary>手工途经点的简介（可选，箭头靠近与点击时展示）。</summary>
    public string Desc { get; set; } = "";
    /// <summary>手工途经点是否计入完成（默认否，4.2）。</summary>
    public bool Counted { get; set; }

    public RouteEditPoint Clone() => new() { X = X, Y = Y, Id = Id, Name = Name, Desc = Desc, Counted = Counted };
}

/// <summary>编辑态里的一段折线。线段是「用户点选顺序直连」，不做寻路。</summary>
public sealed class RouteEditSegment
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Color { get; set; } = "";
    public List<RouteEditPoint> Points { get; set; } = new();

    public RouteEditSegment Clone() => new()
    {
        Id = Id, Name = Name, Color = Color,
        Points = Points.Select(p => p.Clone()).ToList(),
    };
}

/// <summary>点编辑用到的纯几何：命中判断与插入位置计算（不碰 WPF，可直接单测）。</summary>
public static class RouteEditGeometry
{
    public static double Distance(double ax, double ay, double bx, double by)
    {
        double dx = bx - ax, dy = by - ay;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>点到线段的最短距离；退化成点时按点距算。</summary>
    public static double DistanceToSegment(double ax, double ay, double bx, double by, double px, double py)
    {
        double dx = bx - ax, dy = by - ay;
        double len2 = dx * dx + dy * dy;
        double t = len2 <= 1e-12 ? 0 : Math.Clamp(((px - ax) * dx + (py - ay) * dy) / len2, 0, 1);
        return Distance(ax + dx * t, ay + dy * t, px, py);
    }

    /// <summary>命中已选点：返回半径内最近的下标，没有则 -1。</summary>
    public static int HitPointIndex(IReadOnlyList<RouteEditPoint> points, double x, double y, double radius)
    {
        int best = -1;
        double bestDistance = radius;
        for (int i = 0; i < points.Count; i++)
        {
            double d = Distance(points[i].X, points[i].Y, x, y);
            if (d > bestDistance) continue;
            bestDistance = d;
            best = i;
        }
        return best;
    }

    /// <summary>
    /// 命中折线：返回插入位置（插到 index-1 与 index 之间，恒为 1..Count-1），
    /// 没命中半径内任何一段时返回 -1，并给出最近一段的距离。
    /// </summary>
    public static int InsertionIndex(IReadOnlyList<RouteEditPoint> points, double x, double y,
        double radius, out double distance)
    {
        distance = double.MaxValue;
        if (points.Count < 2) return -1;
        int index = -1;
        for (int i = 0; i + 1 < points.Count; i++)
        {
            double d = DistanceToSegment(points[i].X, points[i].Y, points[i + 1].X, points[i + 1].Y, x, y);
            if (d > radius || d >= distance) continue;
            distance = d;
            index = i + 1;
        }
        return index;
    }
}

/// <summary>撤销/重做的一份状态：段集合 + 当前段下标（切换段也能撤销）。</summary>
public sealed class RouteEditSnapshot
{
    public List<RouteEditSegment> Segments { get; set; } = new();
    public int Active { get; set; }
}

/// <summary>撤销 / 重做：快照式（每次改动前整段深拷贝，简单可靠）。</summary>
public sealed class RouteEditHistory
{
    private const int MaxDepth = 50;
    private readonly List<RouteEditSnapshot> _undo = new();
    private readonly List<RouteEditSnapshot> _redo = new();

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    public void Reset()
    {
        _undo.Clear();
        _redo.Clear();
    }

    /// <summary>记录一次改动前的状态（同时清空重做栈）。active 是改动前的当前段下标。</summary>
    public void Push(IEnumerable<RouteEditSegment> before, int active = -1)
    {
        _undo.Add(new RouteEditSnapshot { Segments = RouteEditSceneBuilder.Clone(before), Active = active });
        if (_undo.Count > MaxDepth) _undo.RemoveAt(0);
        _redo.Clear();
    }

    public RouteEditSnapshot? Undo(IEnumerable<RouteEditSegment> current, int active = -1)
    {
        if (_undo.Count == 0) return null;
        _redo.Add(new RouteEditSnapshot { Segments = RouteEditSceneBuilder.Clone(current), Active = active });
        var state = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        return state;
    }

    public RouteEditSnapshot? Redo(IEnumerable<RouteEditSegment> current, int active = -1)
    {
        if (_redo.Count == 0) return null;
        _undo.Add(new RouteEditSnapshot { Segments = RouteEditSceneBuilder.Clone(current), Active = active });
        var state = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        return state;
    }
}

/// <summary>编辑态 ⇄ 自定义路线场景（scene）的双向转换，纯函数。</summary>
public static class RouteEditSceneBuilder
{
    public static List<RouteEditSegment> Clone(IEnumerable<RouteEditSegment> segments) =>
        segments.Select(s => s.Clone()).ToList();

    /// <summary>编辑结果 → scene：每段一条折线，并按段生成分组（保证颜色/名称不丢）。</summary>
    public static CustomRouteScene Build(IEnumerable<RouteEditSegment> segments)
    {
        var scene = new CustomRouteScene();
        var list = segments?.ToList() ?? new List<RouteEditSegment>();
        int manual = 0;   // 手工落点编号（「途经点 N」），跨段连续
        foreach (var point in list.SelectMany(s => s.Points))
            if (point.Id != 0 && !scene.Order.Contains(point.Id))
                scene.Order.Add(point.Id);
        foreach (var seg in list)
        {
            // 单点不成折线（校验要求每条折线至少 2 点），但它作为点位仍留在 order 里
            if (seg.Points.Count < 2) continue;
            int lineIndex = scene.Lines.Count;
            scene.Lines.Add(seg.Points.Select(p => new[] { p.X, p.Y, (double)p.Id }).ToList());
            // 手工落点（id 0）的名称与「计入完成」跟着折线一起存，编辑往返不丢
            for (int i = 0; i < seg.Points.Count; i++)
            {
                var point = seg.Points[i];
                if (point.Id != 0) continue;
                manual++;
                scene.Marks.Add(new CustomRouteMark
                {
                    Line = lineIndex,
                    Index = i,
                    Name = string.IsNullOrWhiteSpace(point.Name) ? "途经点 " + manual : point.Name,
                    Counted = point.Counted,
                    Desc = string.IsNullOrWhiteSpace(point.Desc) ? null : point.Desc,
                });
            }
            scene.Groups.Add(new CustomRouteGroup
            {
                Id = seg.Id ?? "",
                Name = seg.Name ?? "",
                Color = seg.Color ?? "",
                Dashed = false,
                LineFrom = lineIndex,
                LineTo = lineIndex + 1,
            });
        }
        return scene;
    }

    /// <summary>scene → 可编辑的段：按 groups 的折线区间还原每段颜色与名称，途经点（id 0）同样保留。</summary>
    public static List<RouteEditSegment> FromScene(CustomRouteScene? scene, string fallbackColor)
    {
        var list = new List<RouteEditSegment>();
        if (scene?.Lines == null) return list;
        var groups = scene.Groups ?? new List<CustomRouteGroup>();
        for (int index = 0; index < scene.Lines.Count; index++)
        {
            var line = scene.Lines[index];
            if (line == null) continue;
            var seg = new RouteEditSegment { Color = fallbackColor ?? "" };
            var group = groups.FirstOrDefault(g =>
                index >= g.LineFrom && index < (g.LineTo == -1 ? scene.Lines.Count : g.LineTo));
            if (group != null)
            {
                seg.Id = group.Id ?? "";
                seg.Name = group.Name ?? "";
                if (!string.IsNullOrWhiteSpace(group.Color)) seg.Color = group.Color;
            }
            var marks = scene.Marks ?? new List<CustomRouteMark>();
            int manual = 0;
            for (int i = 0; i < line.Count; i++)
            {
                var value = line[i];
                if (value == null || value.Length < 2) continue;
                long id = value.Length > 2 ? (long)value[2] : 0;
                var point = new RouteEditPoint { X = value[0], Y = value[1], Id = id };
                if (id == 0)
                {
                    manual++;
                    point.Name = "途经点 " + manual;
                    var mark = marks.FirstOrDefault(m => m.Line == index && m.Index == i);
                    if (mark != null)
                    {
                        if (!string.IsNullOrWhiteSpace(mark.Name)) point.Name = mark.Name;
                        point.Counted = mark.Counted;
                        point.Desc = mark.Desc ?? "";
                    }
                }
                seg.Points.Add(point);
            }
            list.Add(seg);
        }
        return list;
    }
}