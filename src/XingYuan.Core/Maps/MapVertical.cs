using System.Globalization;

namespace XingYuan.Core.Maps;

/// <summary>
/// 点位相对某一参照层的高度方向。游戏里点位带高度（wy），玩家的高度我们不一定知道，
/// 所以「同一张图上有没有上下层」和「我相对某个已知高度在哪」是两件事，这里分开表达。
/// </summary>
public enum VerticalSide
{
    /// <summary>没有高度数据，界面必须说「高度未知」，不能当成同一层。</summary>
    Unknown,

    /// <summary>高差在容差以内，算同一层。</summary>
    Same,

    /// <summary>点位比参照层高，也就是在你头上。</summary>
    Above,

    /// <summary>点位比参照层低，也就是在你脚下。</summary>
    Below,
}

/// <summary>一次上下判定的结果：方向 + 高差（点位高度减参照高度，单位米）。</summary>
public readonly record struct VerticalRelation(VerticalSide Side, double? Delta)
{
    /// <summary>是否明确分出了上下（用于决定要不要提示「找入口」）。</summary>
    public bool IsStacked => Side is VerticalSide.Above or VerticalSide.Below;

    public override string ToString() => Delta is { } delta
        ? string.Create(CultureInfo.InvariantCulture, $"{Side} {delta:0.#}")
        : Side.ToString();
}

/// <summary>同址另一个点位：<see cref="DeltaY"/> = 它的高度 − 本点位高度（正数代表在上方）。</summary>
public readonly record struct VerticalNeighbor(string Id, double DeltaY)
{
    public double AbsDelta => Math.Abs(DeltaY);

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Id} {(DeltaY >= 0 ? "+" : "-")}{Math.Abs(DeltaY):0.#}");
}

/// <summary>
/// 竖向分层的纯计算：判断上下三态、找出「同址多层」的点位簇。不读写文件、不碰界面，冒烟可直接喂数据。
/// 阈值都是实测口径：水平 10 米内、高差 6 米以上才算两层（再小就是坡道，不是楼层）。
/// </summary>
public static class MapVertical
{
    /// <summary>同址判定的水平半径（米）。</summary>
    public const double StackRadiusMeters = 10;

    /// <summary>同址判定要求的最小高差（米）。</summary>
    public const double StackDeltaMeters = 6;

    /// <summary>判定「同一层」的容差（米）：差得比它多就明确说头上/脚下。</summary>
    public const double SameLevelMeters = 2;

    /// <summary>把点位高度与参照高度比出方向；任一为空一律 <see cref="VerticalSide.Unknown"/>。</summary>
    public static VerticalRelation Judge(double? pointY, double? referenceY, double sameLevelMeters = SameLevelMeters)
    {
        if (pointY is not { } point || referenceY is not { } reference) return new VerticalRelation(VerticalSide.Unknown, null);
        if (double.IsNaN(point) || double.IsNaN(reference) || double.IsInfinity(point) || double.IsInfinity(reference))
        {
            return new VerticalRelation(VerticalSide.Unknown, null);
        }

        var delta = MapPackage.Round(point - reference);
        var side = delta > sameLevelMeters
            ? VerticalSide.Above
            : delta < -sameLevelMeters
                ? VerticalSide.Below
                : VerticalSide.Same;
        return new VerticalRelation(side, delta);
    }

    /// <summary>
    /// 按水平距离建「同址多层」索引。只有带高度的点位能参与：两个点位水平相距不超过
    /// <see cref="StackRadiusMeters"/> 且高差不少于 <see cref="StackDeltaMeters"/> 才算一层之隔。
    /// </summary>
    public static MapStackIndex Stack(IEnumerable<MapPoint> points)
    {
        var list = points.Where(point => point.Y is { } height && double.IsFinite(height)).ToArray();
        if (list.Length < 2) return MapStackIndex.Empty;

        var cells = new Dictionary<(long, long), List<int>>();
        for (var i = 0; i < list.Length; i++)
        {
            var key = Cell(list[i].X, list[i].Z);
            if (!cells.TryGetValue(key, out var bucket))
            {
                bucket = new List<int>();
                cells[key] = bucket;
            }

            bucket.Add(i);
        }

        var neighbors = new Dictionary<string, List<VerticalNeighbor>>(StringComparer.Ordinal);
        var radius2 = StackRadiusMeters * StackRadiusMeters;
        for (var i = 0; i < list.Length; i++)
        {
            var point = list[i];
            var (cx, cz) = Cell(point.X, point.Z);
            for (var dx = -1; dx <= 1; dx++)
            {
                for (var dz = -1; dz <= 1; dz++)
                {
                    if (!cells.TryGetValue((cx + dx, cz + dz), out var bucket)) continue;
                    foreach (var j in bucket)
                    {
                        if (j <= i) continue;
                        var other = list[j];
                        var ddx = other.X - point.X;
                        var ddz = other.Z - point.Z;
                        if (ddx * ddx + ddz * ddz > radius2) continue;

                        var delta = MapPackage.Round(other.Y!.Value - point.Y!.Value);
                        if (Math.Abs(delta) < StackDeltaMeters) continue;

                        Add(neighbors, point.Id, new VerticalNeighbor(other.Id, delta));
                        Add(neighbors, other.Id, new VerticalNeighbor(point.Id, -delta));
                    }
                }
            }
        }

        if (neighbors.Count == 0) return MapStackIndex.Empty;

        foreach (var (id, bucket) in neighbors)
        {
            bucket.Sort(CompareNeighbor);
            neighbors[id] = bucket;
        }

        return new MapStackIndex(neighbors);
    }

    /// <summary>同址邻居排序：高差大的在前（最需要提示），同高差按 id，保证两次运行顺序一致。</summary>
    private static int CompareNeighbor(VerticalNeighbor a, VerticalNeighbor b)
    {
        var byDelta = b.AbsDelta.CompareTo(a.AbsDelta);
        return byDelta != 0 ? byDelta : string.CompareOrdinal(a.Id, b.Id);
    }

    private static void Add(Dictionary<string, List<VerticalNeighbor>> map, string id, VerticalNeighbor neighbor)
    {
        if (!map.TryGetValue(id, out var list))
        {
            list = new List<VerticalNeighbor>();
            map[id] = list;
        }

        list.Add(neighbor);
    }

    private static (long X, long Z) Cell(double x, double z) =>
        ((long)Math.Floor(x / StackRadiusMeters), (long)Math.Floor(z / StackRadiusMeters));
}

/// <summary>一张图的「同址多层」索引：查某个点位是否有上下层邻居，以及差多少米。</summary>
public sealed class MapStackIndex
{
    private readonly Dictionary<string, List<VerticalNeighbor>> _neighbors;

    internal MapStackIndex(Dictionary<string, List<VerticalNeighbor>> neighbors)
    {
        _neighbors = neighbors;
        StackedPoints = neighbors.Count;
    }

    /// <summary>没有上下层时的空索引（用 <see cref="StackedPoints"/> 判空即可）。</summary>
    public static MapStackIndex Empty { get; } = new(new Dictionary<string, List<VerticalNeighbor>>(StringComparer.Ordinal));

    /// <summary>处在同址多层里的点位数（一个点位可能对上多个邻居）。</summary>
    public int StackedPoints { get; }

    public bool Contains(string id) => _neighbors.ContainsKey(id);

    /// <summary>某个点位的上下层邻居，高差大的在前；没有就返回空表。</summary>
    public IReadOnlyList<VerticalNeighbor> NeighborsOf(string id) =>
        _neighbors.TryGetValue(id, out var list) ? list : [];

    /// <summary>上方邻居里最低的那一个（最可能「走两步就到」的那层）；没有返回 null。</summary>
    public VerticalNeighbor? NearestAbove(string id) =>
        Nearest(_neighbors.TryGetValue(id, out var list) ? list : [], above: true);

    /// <summary>下方邻居里最高的那一个；没有返回 null。</summary>
    public VerticalNeighbor? NearestBelow(string id) =>
        Nearest(_neighbors.TryGetValue(id, out var list) ? list : [], above: false);

    private static VerticalNeighbor? Nearest(List<VerticalNeighbor> list, bool above)
    {
        VerticalNeighbor? best = null;
        foreach (var neighbor in list)
        {
            if (above ? neighbor.DeltaY <= 0 : neighbor.DeltaY >= 0) continue;
            if (best is null || neighbor.AbsDelta < best.Value.AbsDelta) best = neighbor;
        }

        return best;
    }
}
