using System.Collections.Generic;

namespace XingYuan.Core.Navigation;

/// <summary>
/// 一平方米一格的可走网格。由 navmesh 光栅化或人工补路生成：
/// 游戏导航网格（AzurPromiliaData 的 nav_mesh）半径为 0.5m、坡度 50°，1m 网格足以保留可通行拓扑。
/// </summary>
public sealed class NavGrid
{
    private readonly bool[] _walkable;

    public NavGrid(int width, int height, double originX, double originZ)
    {
        Width = width;
        Height = height;
        OriginX = originX;
        OriginZ = originZ;
        _walkable = new bool[width * height];
    }

    public int Width { get; }
    public int Height { get; }
    public double OriginX { get; }
    public double OriginZ { get; }

    public bool InBounds(int cx, int cz) => cx >= 0 && cz >= 0 && cx < Width && cz < Height;

    public bool IsWalkable(int cx, int cz) => InBounds(cx, cz) && _walkable[cz * Width + cx];

    public void SetWalkable(int cx, int cz, bool walkable)
    {
        if (!InBounds(cx, cz)) return;
        _walkable[cz * Width + cx] = walkable;
    }

    public void FillRect(int x, int z, int w, int h, bool walkable)
    {
        for (var cz = z; cz < z + h; cz++)
        {
            for (var cx = x; cx < x + w; cx++)
            {
                SetWalkable(cx, cz, walkable);
            }
        }
    }

    public (int X, int Z) ToCell(Vec2 world) =>
        ((int)Math.Floor(world.X - OriginX), (int)Math.Floor(world.Y - OriginZ));

    public Vec2 ToWorld(int cx, int cz) =>
        new(OriginX + cx + 0.5, OriginZ + cz + 0.5);

    /// <summary>
    /// 8 邻域 A*。1m 格 + 对角 1.414 的代价，单张图 512×512 内毫秒级完成，不需要预先做分区。
    /// 返回世界坐标折线（含起点与终点）；无路时返回空。
    /// </summary>
    public IReadOnlyList<Vec2> FindPath(Vec2 start, Vec2 goal, int maxExpansions = 200_000)
    {
        var startCell = ToCell(start);
        var goalCell = ToCell(goal);
        if (!InBounds(goalCell.X, goalCell.Z)) return Array.Empty<Vec2>();
        if (!IsWalkable(goalCell.X, goalCell.Z)) goalCell = NearestWalkable(goalCell.X, goalCell.Z);
        if (goalCell.X < 0) return Array.Empty<Vec2>();
        if (!IsWalkable(startCell.X, startCell.Z)) startCell = NearestWalkable(startCell.X, startCell.Z);
        if (startCell.X < 0) return Array.Empty<Vec2>();

        var open = new PriorityQueue<(int X, int Z), double>();
        var gScore = new Dictionary<(int, int), double>();
        var cameFrom = new Dictionary<(int, int), (int, int)>();

        gScore[startCell] = 0;
        open.Enqueue(startCell, Heuristic(startCell, goalCell));

        var expansions = 0;
        while (open.Count > 0 && expansions++ < maxExpansions)
        {
            var current = open.Dequeue();
            if (current == goalCell)
            {
                return Reconstruct(cameFrom, current, start, goal);
            }

            var currentG = gScore[current];
            foreach (var (dx, dz) in Neighbors)
            {
                var nx = current.X + dx;
                var nz = current.Z + dz;
                if (!IsWalkable(nx, nz)) continue;

                // 禁止贴角穿越：对角移动时两侧必须至少一侧可走。
                if (dx != 0 && dz != 0 && !IsWalkable(current.X + dx, current.Z) && !IsWalkable(current.X, current.Z + dz))
                {
                    continue;
                }

                var stepCost = dx != 0 && dz != 0 ? 1.41421356 : 1.0;
                var tentative = currentG + stepCost;
                var key = (nx, nz);
                if (gScore.TryGetValue(key, out var known) && known <= tentative) continue;

                gScore[key] = tentative;
                cameFrom[key] = current;
                open.Enqueue(key, tentative + Heuristic(key, goalCell));
            }
        }

        return Array.Empty<Vec2>();
    }

    private (int X, int Z) NearestWalkable(int cx, int cz)
    {
        for (var radius = 1; radius <= 8; radius++)
        {
            for (var dz = -radius; dz <= radius; dz++)
            {
                for (var dx = -radius; dx <= radius; dx++)
                {
                    if (IsWalkable(cx + dx, cz + dz)) return (cx + dx, cz + dz);
                }
            }
        }

        return (-1, -1);
    }

    private IReadOnlyList<Vec2> Reconstruct(
        Dictionary<(int, int), (int, int)> cameFrom,
        (int X, int Z) goal,
        Vec2 start,
        Vec2 goalWorld)
    {
        var cells = new List<(int X, int Z)> { goal };
        var cursor = goal;
        while (cameFrom.TryGetValue(cursor, out var prev))
        {
            cells.Add(prev);
            cursor = prev;
        }

        var path = new List<Vec2>(cells.Count + 1) { start };
        for (var i = cells.Count - 1; i >= 0; i--)
        {
            path.Add(ToWorld(cells[i].X, cells[i].Z));
        }

        path.Add(goalWorld);
        return path;
    }

    private static double Heuristic((int X, int Z) a, (int X, int Z) b)
    {
        var dx = Math.Abs(a.X - b.X);
        var dz = Math.Abs(a.Z - b.Z);
        // octile distance：与 8 邻域代价一致，保证 admissible。
        return (dx + dz) + (1.41421356 - 2) * Math.Min(dx, dz);
    }

    private static readonly (int, int)[] Neighbors =
    {
        (1, 0), (-1, 0), (0, 1), (0, -1),
        (1, 1), (1, -1), (-1, 1), (-1, -1),
    };
}
