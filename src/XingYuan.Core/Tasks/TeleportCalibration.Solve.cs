using XingYuan.Core.Vision;

namespace XingYuan.Core.Tasks;

/// <summary>配准的几何内核：半径/均值/共线判定/距离与匹配对。与主文件同属一个 partial 类，拆分只为守住单文件行数红线。</summary>
public static partial class TeleportCalibration
{

    private static double Radius(IReadOnlyList<Vec2> points, Vec2 mean)
    {
        if (points.Count == 0) return 0;
        var sum = 0.0;
        foreach (var point in points)
        {
            var dx = point.X - mean.X;
            var dy = point.Y - mean.Y;
            sum += dx * dx + dy * dy;
        }

        return Math.Sqrt(sum / points.Count);
    }

    private static Vec2 Mean(IReadOnlyList<MatchPair> pairs, Func<MatchPair, Vec2> selector)
    {
        var sum = default(Vec2);
        foreach (var pair in pairs)
        {
            var point = selector(pair);
            sum = new Vec2(sum.X + point.X, sum.Y + point.Y);
        }

        return new Vec2(sum.X / pairs.Count, sum.Y / pairs.Count);
    }

    /// <summary>共线判定：最大三角形面积 ÷ 最长边² 低于阈值即退化。</summary>
    private static bool IsCollinear(IReadOnlyList<MatchPair> pairs, Func<MatchPair, Vec2> selector)
    {
        var best = 0.0;
        var longest = 0.0;
        for (var i = 0; i < pairs.Count; i++)
        {
            for (var j = i + 1; j < pairs.Count; j++)
            {
                var a = selector(pairs[i]);
                var b = selector(pairs[j]);
                longest = Math.Max(longest, Distance(a, b));
                for (var k = j + 1; k < pairs.Count; k++)
                {
                    var c = selector(pairs[k]);
                    best = Math.Max(best, Math.Abs((b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y)) / 2.0);
                }
            }
        }

        return longest < 1e-6 || best / (longest * longest) < MinCollinearityRatio;
    }

    private static double Distance(Vec2 a, Vec2 b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}

/// <summary>一对配准点：世界坐标与它在地图视图里的像素。</summary>
public readonly record struct MatchPair(Vec2 World, Vec2 Pixel);
