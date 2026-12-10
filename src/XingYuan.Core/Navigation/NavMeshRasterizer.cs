using System.Buffers.Binary;
using System.Diagnostics;
using XingYuan.Core.Maps;

namespace XingYuan.Core.Navigation;

/// <summary>每格的语义标签（位标志）。地图区域与导航面片会合并到同一位里。</summary>
[Flags]
public enum NavCellTag : byte
{
    None = 0,
    Walkable = 1 << 0,
    Road = 1 << 1,
    Water = 1 << 2,
    Combat = 1 << 3,
    Safe = 1 << 4,
    Obstacle = 1 << 5,
}

/// <summary>烘焙参数。格子边长固定 1m（技术路线 2-2 的口径），可以按图放大但默认不动。</summary>
public sealed record NavBakeOptions
{
    public const double DefaultCellSize = 1.0;

    /// <summary>小于这个格数的连通域算孤岛，烘焙时直接剪掉（进不去的格子只会把 A* 带进死路）。</summary>
    public const int DefaultMinComponentCells = 4;

    public double CellSize { get; init; } = DefaultCellSize;

    public int MinComponentCells { get; init; } = DefaultMinComponentCells;

    public static NavBakeOptions Default { get; } = new();
}

/// <summary>烘焙统计，进日志与断言。</summary>
public sealed record NavBakeStats(
    int Width,
    int Height,
    int TotalCells,
    int WalkableCells,
    int Components,
    int LargestComponentCells,
    int PrunedCells,
    double BakeMs)
{
    public double WalkableRatio => TotalCells == 0 ? 0 : (double)WalkableCells / TotalCells;

    public override string ToString() =>
        $"{Width}x{Height} 可走 {WalkableCells}/{TotalCells}（{WalkableRatio:P1}） 连通域 {Components} 最大 {LargestComponentCells} 剪掉 {PrunedCells} 烘焙 {BakeMs:0.0}ms";
}

/// <summary>
/// 烘焙产物：可走网格 + 每格标签 + 连通域编号。
/// 为什么标签要单独存：A* 只关心"能不能过"，但路线执行器要区分"走大路"和"趟浅水"，
/// 覆盖率和采集也要知道哪块是水、哪块是战斗区，靠一张 bool 表是问不出来的。
/// </summary>
public sealed class BakedNavGrid
{
    public BakedNavGrid(NavGrid grid, byte[] tags, int[] components, NavBakeStats stats)
    {
        Grid = grid;
        Tags = tags;
        Components = components;
        Stats = stats;
    }

    public NavGrid Grid { get; }

    /// <summary>每格 <see cref="NavCellTag"/>，长度 = Width*Height，行优先（z*Width+x）。</summary>
    public byte[] Tags { get; }

    /// <summary>每格连通域编号；0 = 不可走。</summary>
    public int[] Components { get; }

    public NavBakeStats Stats { get; private set; }

    public int Width => Grid.Width;

    public int Height => Grid.Height;

    public double OriginX => Grid.OriginX;

    public double OriginZ => Grid.OriginZ;

    public NavCellTag TagAt(int cx, int cz) =>
        Grid.InBounds(cx, cz) ? (NavCellTag)Tags[(cz * Width) + cx] : NavCellTag.None;

    public int ComponentAt(int cx, int cz) => Grid.InBounds(cx, cz) ? Components[(cz * Width) + cx] : 0;

    public bool IsWalkable(int cx, int cz) => Grid.IsWalkable(cx, cz);

    public NavCellTag TagAtWorld(Vec2 world)
    {
        var (cx, cz) = Grid.ToCell(world);
        return TagAt(cx, cz);
    }

    /// <summary>把小于 <paramref name="minCells"/> 的连通域整块剪掉，返回剪掉的格数。</summary>
    public int PruneIsolated(int minCells)
    {
        if (minCells <= 1) return 0;

        var sizes = new Dictionary<int, int>();
        foreach (var component in Components)
        {
            if (component == 0) continue;
            sizes[component] = sizes.GetValueOrDefault(component) + 1;
        }

        var pruned = 0;
        for (var i = 0; i < Components.Length; i++)
        {
            var component = Components[i];
            if (component == 0 || sizes[component] >= minCells) continue;
            Components[i] = 0;
            Tags[i] = (byte)((NavCellTag)Tags[i] & ~(NavCellTag.Walkable | NavCellTag.Road | NavCellTag.Water));
            var (cx, cz) = (i % Width, i / Width);
            Grid.SetWalkable(cx, cz, false);
            pruned++;
        }

        if (pruned > 0)
        {
            Stats = Stats with
            {
                WalkableCells = Stats.WalkableCells - pruned,
                LargestComponentCells = sizes.Where(kv => kv.Value >= minCells).Select(kv => kv.Value).DefaultIfEmpty(0).Max(),
                PrunedCells = Stats.PrunedCells + pruned,
            };
        }

        return pruned;
    }

    /// <summary>二进制落盘（确定性：同样的网格永远同样的字节）。</summary>
    public byte[] ToBytes()
    {
        var buffer = new byte[32 + Tags.Length + (Components.Length * 4)];
        var span = buffer.AsSpan();
        "XYNG"u8.CopyTo(span);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(span[8..], Width);
        BinaryPrimitives.WriteInt32LittleEndian(span[12..], Height);
        BinaryPrimitives.WriteDoubleLittleEndian(span[16..], OriginX);
        BinaryPrimitives.WriteDoubleLittleEndian(span[24..], OriginZ);
        Tags.CopyTo(buffer, 32);
        for (var i = 0; i < Components.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(span[(32 + Tags.Length + (i * 4))..], Components[i]);
        }

        return buffer;
    }

    public static BakedNavGrid FromBytes(byte[] buffer)
    {
        if (buffer.Length < 32 || !buffer.AsSpan(0, 4).SequenceEqual("XYNG"u8))
        {
            throw new InvalidDataException("不是 navgrid 文件（magic/长度不对）");
        }

        var version = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(4));
        if (version != 1) throw new InvalidDataException($"navgrid 版本 {version} 读不了");
        var width = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(8));
        var height = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(12));
        var originX = BinaryPrimitives.ReadDoubleLittleEndian(buffer.AsSpan(16));
        var originZ = BinaryPrimitives.ReadDoubleLittleEndian(buffer.AsSpan(24));
        var cells = width * height;
        if (buffer.Length != 32 + cells + (cells * 4))
        {
            throw new InvalidDataException("navgrid 长度与宽高不符");
        }

        var tags = buffer.AsSpan(32, cells).ToArray();
        var components = new int[cells];
        for (var i = 0; i < cells; i++)
        {
            components[i] = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(32 + cells + (i * 4)));
        }

        var grid = new NavGrid(width, height, originX, originZ);
        var walkable = 0;
        var largest = 0;
        var componentSizes = new Dictionary<int, int>();
        for (var i = 0; i < cells; i++)
        {
            var isWalkable = ((NavCellTag)tags[i] & NavCellTag.Walkable) != 0;
            grid.SetWalkable(i % width, i / width, isWalkable);
            if (!isWalkable) continue;
            walkable++;
            if (components[i] != 0) componentSizes[components[i]] = componentSizes.GetValueOrDefault(components[i]) + 1;
        }

        foreach (var size in componentSizes.Values)
        {
            if (size > largest) largest = size;
        }

        var stats = new NavBakeStats(width, height, cells, walkable, componentSizes.Count, largest, 0, 0);
        return new BakedNavGrid(grid, tags, components, stats);
    }
}

/// <summary>
/// navmesh / 区域多边形 → 1m 可走网格。
///
/// 判定口径（写死在这里，别处不许再实现一份）：
/// 1. 格子中心落在多边形内 → 整格算覆盖；
/// 2. 中心虽然在多边形的外接框内但落在多边形外时，再取 2×2 子采样，≥2 个点在里面才算覆盖
///    （窄走廊/斜坡贴边不至于整条变空）；
/// 3. 障碍永远压过可走，水压过路，路压过普通可走——顺序与 <see cref="MapGeometry.TagAt"/> 一致；
/// 4. 烘焙完按 4 连通做连通域，小于 <see cref="NavBakeOptions.MinComponentCells"/> 的孤岛剪掉。
/// </summary>
public static class NavMeshRasterizer
{
    public static BakedNavGrid Bake(MapPackage package, NavBakeOptions? options = null)
    {
        var started = Stopwatch.StartNew();
        var opts = options ?? NavBakeOptions.Default;
        var cell = opts.CellSize <= 0 ? NavBakeOptions.DefaultCellSize : opts.CellSize;

        var shapes = new List<(MapRegionTag Tag, IReadOnlyList<Vec2> Polygon)>();
        shapes.AddRange(package.NavMesh.Select(n => (n.Tag, n.Polygon)));
        shapes.AddRange(package.Regions.Select(r => (r.Tag, r.Polygon)));

        var bounds = ComputeBounds(shapes);
        if (bounds.Width <= 0 && bounds.Height <= 0)
        {
            var empty = new NavGrid(1, 1, 0, 0);
            return new BakedNavGrid(empty, [0], [0], new NavBakeStats(1, 1, 1, 0, 0, 0, 0, started.Elapsed.TotalMilliseconds));
        }

        var originX = Math.Floor(bounds.MinX / cell) * cell;
        var originZ = Math.Floor(bounds.MinZ / cell) * cell;
        // 至少留一格边，避免正好贴边的多边形被裁掉一半。
        var width = (int)Math.Ceiling(((bounds.MaxX - originX) / cell)) + 1;
        var height = (int)Math.Ceiling(((bounds.MaxZ - originZ) / cell)) + 1;
        var grid = new NavGrid(width, height, originX, originZ);
        var tags = new byte[width * height];

        foreach (var (tag, polygon) in shapes)
        {
            if (polygon.Count < 3) continue;
            var shapeBounds = MapGeometry.BoundsOf(polygon);
            var minX = Math.Max(0, (int)Math.Floor((shapeBounds.MinX - originX) / cell));
            var maxX = Math.Min(width - 1, (int)Math.Ceiling((shapeBounds.MaxX - originX) / cell));
            var minZ = Math.Max(0, (int)Math.Floor((shapeBounds.MinZ - originZ) / cell));
            var maxZ = Math.Min(height - 1, (int)Math.Ceiling((shapeBounds.MaxZ - originZ) / cell));

            for (var cz = minZ; cz <= maxZ; cz++)
            {
                for (var cx = minX; cx <= maxX; cx++)
                {
                    if (!CoversCell(polygon, originX, originZ, cell, cx, cz)) continue;
                    var index = (cz * width) + cx;
                    tags[index] = Merge(tags[index], tag);
                }
            }
        }

        var walkable = 0;
        for (var i = 0; i < tags.Length; i++)
        {
            var isWalkable = ((NavCellTag)tags[i] & NavCellTag.Walkable) != 0;
            grid.SetWalkable(i % width, i / width, isWalkable);
            if (isWalkable) walkable++;
        }

        var components = Label(grid);
        var (count, largest) = ComponentSizes(components);
        var result = new BakedNavGrid(grid, tags, components, new NavBakeStats(
            width, height, tags.Length, walkable, count, largest, 0, started.Elapsed.TotalMilliseconds));

        if (opts.MinComponentCells > 1) result.PruneIsolated(opts.MinComponentCells);
        return result;
    }

    private static Bounds ComputeBounds(List<(MapRegionTag Tag, IReadOnlyList<Vec2> Polygon)> shapes)
    {
        double minX = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        foreach (var (_, polygon) in shapes)
        {
            foreach (var vertex in polygon)
            {
                if (vertex.X < minX) minX = vertex.X;
                if (vertex.X > maxX) maxX = vertex.X;
                if (vertex.Y < minZ) minZ = vertex.Y;
                if (vertex.Y > maxZ) maxZ = vertex.Y;
            }
        }

        return minX > maxX ? default : new Bounds(minX, minZ, maxX, maxZ);
    }

    private static bool CoversCell(IReadOnlyList<Vec2> polygon, double originX, double originZ, double cell, int cx, int cz)
    {
        var x0 = originX + (cx * cell);
        var z0 = originZ + (cz * cell);
        var center = new Vec2(x0 + (cell / 2), z0 + (cell / 2));
        if (MapGeometry.Contains(polygon, center)) return true;

        var hit = 0;
        if (MapGeometry.Contains(polygon, new Vec2(x0 + (cell * 0.25), z0 + (cell * 0.25)))) hit++;
        if (MapGeometry.Contains(polygon, new Vec2(x0 + (cell * 0.75), z0 + (cell * 0.25)))) hit++;
        if (MapGeometry.Contains(polygon, new Vec2(x0 + (cell * 0.25), z0 + (cell * 0.75)))) hit++;
        if (MapGeometry.Contains(polygon, new Vec2(x0 + (cell * 0.75), z0 + (cell * 0.75)))) hit++;
        return hit >= 2;
    }

    private static byte Merge(byte current, MapRegionTag tag)
    {
        var bits = (NavCellTag)current;
        switch (tag)
        {
            case MapRegionTag.Obstacle:
                bits &= ~(NavCellTag.Walkable | NavCellTag.Road);
                bits |= NavCellTag.Obstacle;
                break;
            case MapRegionTag.Water:
                bits &= ~(NavCellTag.Walkable | NavCellTag.Road);
                bits |= NavCellTag.Water;
                break;
            case MapRegionTag.Road:
                if ((bits & (NavCellTag.Obstacle | NavCellTag.Water)) == 0) bits |= NavCellTag.Walkable | NavCellTag.Road;
                break;
            case MapRegionTag.Walkable:
                if ((bits & (NavCellTag.Obstacle | NavCellTag.Water)) == 0) bits |= NavCellTag.Walkable;
                break;
            case MapRegionTag.Combat:
                bits |= NavCellTag.Combat;
                break;
            case MapRegionTag.Safe:
                bits |= NavCellTag.Safe;
                break;
        }

        return (byte)bits;
    }

    private static int[] Label(NavGrid grid)
    {
        var labels = new int[grid.Width * grid.Height];
        var next = 0;
        var queue = new Queue<(int X, int Z)>();
        for (var cz = 0; cz < grid.Height; cz++)
        {
            for (var cx = 0; cx < grid.Width; cx++)
            {
                if (!grid.IsWalkable(cx, cz) || labels[(cz * grid.Width) + cx] != 0) continue;
                next++;
                labels[(cz * grid.Width) + cx] = next;
                queue.Enqueue((cx, cz));
                while (queue.Count > 0)
                {
                    var (x, z) = queue.Dequeue();
                    TryLabel(x + 1, z);
                    TryLabel(x - 1, z);
                    TryLabel(x, z + 1);
                    TryLabel(x, z - 1);
                }
            }
        }

        return labels;

        void TryLabel(int x, int z)
        {
            if (x < 0 || z < 0 || x >= grid.Width || z >= grid.Height) return;
            var index = (z * grid.Width) + x;
            if (labels[index] != 0 || !grid.IsWalkable(x, z)) return;
            labels[index] = next;
            queue.Enqueue((x, z));
        }
    }

    private static (int Count, int Largest) ComponentSizes(int[] labels)
    {
        var sizes = new Dictionary<int, int>();
        foreach (var label in labels)
        {
            if (label == 0) continue;
            sizes[label] = sizes.GetValueOrDefault(label) + 1;
        }

        var largest = 0;
        foreach (var size in sizes.Values)
        {
            if (size > largest) largest = size;
        }

        return (sizes.Count, largest);
    }
}
