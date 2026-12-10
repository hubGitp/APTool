using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using XingYuan.Core.Maps;

namespace XingYuan.Core.Exploration;

/// <summary>出行方式决定覆盖率半径：步行贴地扫、骑行跑得远但漏细节。</summary>
public enum CoverageMode
{
    Walking = 0,
    Riding = 1,
}

/// <summary>覆盖率网格的几何与半径。默认值即产品值（2-8 原文口径：5 米一格、步行 35m、骑行 100m）。</summary>
public sealed record CoverageOptions
{
    /// <summary>一格多少米。取 5 米：35m / 100m 两个半径都能整除，1 米格会让整图格数涨 25 倍。</summary>
    public double CellSize { get; init; } = 5.0;

    public double WalkingRadius { get; init; } = 35.0;

    public double RidingRadius { get; init; } = 100.0;

    public static CoverageOptions Default { get; } = new();

    public double Radius(CoverageMode mode) => mode == CoverageMode.Riding ? RidingRadius : WalkingRadius;
}

/// <summary>一次可撤销的改动：标记（<see cref="CoverageActionKind.Mark"/>）或清空（<see cref="CoverageActionKind.Reset"/>）。</summary>
public enum CoverageActionKind
{
    Mark = 0,
    Reset = 1,
}

/// <summary>
/// 2-8 扫图覆盖率：在地图上按出行方式把走过的路铺成格子，算「已扫格 / 总格」的百分比。
///
/// 三条硬约束：
/// 1. 格网是自建的 5 米格（<see cref="CoverageOptions.CellSize"/>）。没有复用 <c>Navigation.NavGrid</c>：
///    它的 <c>ToCell/ToWorld</c> 写死了「一格 = 1 米」，套到 5 米格上要改动它，而动它是 P2-A/P2-B 的门禁面。
/// 2. 每日 04:00（本地墙钟）清空，<see cref="DayKeyAt"/> 决定「现在归哪一天」，
///    <see cref="ResetIfNewDay"/> 幂等：同一天反复调用只在第一次清空。
/// 3. 标记与清空都进撤销栈（<see cref="Undo"/>）：清空也能撤，否则按错一次就丢一天的扫图记录。
///
/// 落盘是确定性 JSON（格序号升序、坐标三位小数、LF 换行），同一状态两次保存字节一致。
/// </summary>
public sealed class CoverageMap
{
    /// <summary>状态 schema 版本。加字段必须同时加校验与说明，不能悄悄改格式。</summary>
    public const int SchemaVersion = 1;

    /// <summary>每日重置点：本地时间 04:00（与游戏内日常刷新对齐）。</summary>
    public static readonly TimeSpan DailyResetTime = TimeSpan.FromHours(4);

    private readonly bool[] _covered;
    private readonly List<UndoEntry> _undo = new();

    private string _dayKey;

    /// <param name="dayKey">当前归属日期（<see cref="DayKeyAt"/>）；空串表示还没定过日，第一次 <see cref="ResetIfNewDay"/> 会落一天。</param>
    public CoverageMap(
        string mapId,
        int width,
        int height,
        double originX,
        double originZ,
        CoverageOptions? options = null,
        string? dayKey = null)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), $"覆盖率网格尺寸非法：{width}×{height}");
        }

        MapId = string.IsNullOrEmpty(mapId) ? string.Empty : mapId;
        Width = width;
        Height = height;
        OriginX = originX;
        OriginZ = originZ;
        Options = options ?? CoverageOptions.Default;
        if (Options.CellSize <= 0) throw new ArgumentOutOfRangeException(nameof(options), "CellSize 必须大于 0");
        _covered = new bool[width * height];
        _dayKey = dayKey ?? string.Empty;
    }

    public string MapId { get; }

    public int Width { get; }

    public int Height { get; }

    public double OriginX { get; }

    public double OriginZ { get; }

    public CoverageOptions Options { get; }

    public double CellSize => Options.CellSize;

    public int TotalCells => Width * Height;

    public int CoveredCells => _covered.Count(c => c);

    /// <summary>覆盖率百分比（0~100）。总格数就是网格面积，所以「扫了一半」是能对比的数字，不是感觉。</summary>
    public double CoveragePercent => TotalCells == 0 ? 0 : CoveredCells * 100.0 / TotalCells;

    /// <summary>当前归属日期（<see cref="DayKeyAt"/> 算出来的 <c>yyyy-MM-dd</c>）。</summary>
    public string DayKey => _dayKey;

    /// <summary>撤销栈深度。</summary>
    public int UndoDepth => _undo.Count;

    /// <summary>最近一次可撤销动作（没有就是 <c>null</c>）。</summary>
    public CoverageActionKind? LastAction => _undo.Count == 0 ? null : _undo[^1].Kind;

    /// <summary>已覆盖的格（行优先序号，升序）。给「骑行覆盖 ⊇ 步行覆盖」这类集合断言用。</summary>
    public IReadOnlyList<int> CoveredIndices
    {
        get
        {
            var list = new List<int>(CoveredCells);
            for (var i = 0; i < _covered.Length; i++)
            {
                if (_covered[i]) list.Add(i);
            }

            return list;
        }
    }

    public bool InBounds(int cx, int cz) => cx >= 0 && cz >= 0 && cx < Width && cz < Height;

    public bool IsCovered(int cx, int cz) => InBounds(cx, cz) && _covered[cz * Width + cx];

    /// <summary>世界坐标 → 格坐标（与 <see cref="NavGrid"/> 同口径：向内取整）。</summary>
    public (int X, int Z) ToCell(double x, double z) =>
        ((int)Math.Floor((x - OriginX) / CellSize), (int)Math.Floor((z - OriginZ) / CellSize));

    /// <summary>格坐标 → 格心世界坐标。</summary>
    public (double X, double Z) ToWorld(int cx, int cz) =>
        (OriginX + ((cx + 0.5) * CellSize), OriginZ + ((cz + 0.5) * CellSize));

    /// <summary>
    /// 标记一次「以 <paramref name="position"/> 为圆心、按 <paramref name="mode"/> 半径」的扫图。
    /// 判据是「格心落在半径内」：格心在半径内才算扫到，避免边缘半格忽有忽无。
    /// 返回本次新点亮的格数（重复扫同一片得 0）；无论点亮几格都记一次可撤销动作。
    /// 网格外的位置一律忽略（不抛、不悄悄扩图）：越界是「走错图了」，该由调用方判定。
    /// </summary>
    public int Mark(Vec2 position, CoverageMode mode = CoverageMode.Walking)
    {
        var radius = Options.Radius(mode);
        var added = new List<int>();
        foreach (var cell in CellsWithin(position, radius))
        {
            if (_covered[cell]) continue;
            _covered[cell] = true;
            added.Add(cell);
        }

        _undo.Add(new UndoEntry(CoverageActionKind.Mark, _dayKey, added.ToArray()));
        return added.Count;
    }

    /// <summary>标记一次并顺手按 <paramref name="local"/> 检查是否跨日（跨日先清空再标记，顺序与玩家体感一致）。</summary>
    public int MarkAt(Vec2 position, CoverageMode mode, DateTimeOffset local)
    {
        ResetIfNewDay(local);
        return Mark(position, mode);
    }

    /// <summary>
    /// 归哪一天：本地墙钟 04:00 之前算前一天，04:00:00 起算当天。
    /// 03:59:59 → 前一天；04:00:00 → 当天（这条边界是 2-8 的原文口径，别的实现常写成 05:00 或按 UTC 切）。
    /// </summary>
    public static string DayKeyAt(DateTimeOffset local)
    {
        var wall = local.DateTime; // 用该 offset 的墙钟，不做时区换算（跨时区/夏令时不在本批范围）
        var day = wall.TimeOfDay < DailyResetTime ? wall.Date.AddDays(-1) : wall.Date;
        return day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    /// <summary>新的一天就把覆盖率清空（这一动作本身可撤销）。返回是否真的重置了。</summary>
    public bool ResetIfNewDay(DateTimeOffset local)
    {
        var key = DayKeyAt(local);
        if (string.Equals(key, _dayKey, StringComparison.Ordinal)) return false;
        Reset(key);
        return true;
    }

    /// <summary>显式清空并记一次可撤销的「重置」动作，返回清掉的格数。</summary>
    public int Reset(string dayKey)
    {
        var covered = CoveredIndices;
        foreach (var cell in covered) _covered[cell] = false;
        _undo.Add(new UndoEntry(CoverageActionKind.Reset, _dayKey, covered.ToArray()));
        _dayKey = dayKey ?? string.Empty;
        return covered.Count;
    }

    /// <summary>
    /// 撤销最近 <paramref name="count"/> 次动作，返回实际撤销的条数。
    /// 重置也能撤销：撤销「重置」会把清空前的格子与那一天的日期一起放回去。
    /// </summary>
    public int Undo(int count = 1)
    {
        var undone = 0;
        for (var i = 0; i < count && _undo.Count > 0; i++)
        {
            var entry = _undo[^1];
            _undo.RemoveAt(_undo.Count - 1);
            switch (entry.Kind)
            {
                case CoverageActionKind.Reset:
                    foreach (var cell in entry.Cells) _covered[cell] = true;
                    _dayKey = entry.DayKey;
                    break;
                default:
                    foreach (var cell in entry.Cells) _covered[cell] = false;
                    break;
            }

            undone++;
        }

        return undone;
    }

    /// <summary>确定性文本：键顺序固定、格序号升序、坐标三位小数、LF 换行、结尾一个换行。</summary>
    public string ToJsonText()
    {
        var covered = new JsonArray();
        foreach (var cell in CoveredIndices) covered.Add(cell);

        var undo = new JsonArray();
        foreach (var entry in _undo)
        {
            var cells = entry.Cells.OrderBy(c => c).ToArray();
            var array = new JsonArray();
            foreach (var cell in cells) array.Add(cell);
            undo.Add(new JsonObject
            {
                ["kind"] = entry.Kind == CoverageActionKind.Reset ? "reset" : "mark",
                ["dayKey"] = entry.DayKey,
                ["cells"] = array,
            });
        }

        var root = new JsonObject
        {
            ["schema"] = SchemaVersion,
            ["mapId"] = MapId,
            ["grid"] = new JsonObject
            {
                ["width"] = Width,
                ["height"] = Height,
                ["cellSize"] = MapPackage.Round(CellSize),
                ["originX"] = MapPackage.Round(OriginX),
                ["originZ"] = MapPackage.Round(OriginZ),
                ["walkingRadius"] = MapPackage.Round(Options.WalkingRadius),
                ["ridingRadius"] = MapPackage.Round(Options.RidingRadius),
            },
            ["dayKey"] = _dayKey,
            ["covered"] = covered,
            ["undo"] = undo,
        };

        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        var text = root.ToJsonString(options);
        return text.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    public byte[] ToJsonBytes() => Encoding.UTF8.GetBytes(ToJsonText());

    public void Save(string path)
    {
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        File.WriteAllText(full, ToJsonText(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    /// <summary>读回。坏文件报 <c>coverage-bad:&lt;detail&gt;</c>，不返回半份覆盖率。</summary>
    public static CoverageMap Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException("coverage-bad:path");
        if (!File.Exists(path)) throw new InvalidDataException("coverage-bad:missing:" + path);
        return Parse(File.ReadAllText(path), path);
    }

    public static CoverageMap Parse(string json, string origin = "coverage")
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"coverage-bad:bad-json:{origin}: {ex.Message}");
        }

        if (root is not JsonObject obj) throw new InvalidDataException($"coverage-bad:bad-json:{origin}");

        var schema = Int(obj, "schema", origin);
        if (schema != SchemaVersion)
        {
            throw new InvalidDataException($"coverage-bad:schema-unsupported:{origin}: schema={schema.ToString(CultureInfo.InvariantCulture)}");
        }

        var grid = obj["grid"] as JsonObject ?? throw new InvalidDataException($"coverage-bad:bad-json:{origin}: 缺 grid");
        var options = new CoverageOptions
        {
            CellSize = Number(grid, "cellSize", origin),
            WalkingRadius = Number(grid, "walkingRadius", origin),
            RidingRadius = Number(grid, "ridingRadius", origin),
        };

        var map = new CoverageMap(
            String(obj, "mapId", origin),
            Int(grid, "width", origin),
            Int(grid, "height", origin),
            Number(grid, "originX", origin),
            Number(grid, "originZ", origin),
            options,
            String(obj, "dayKey", origin));

        foreach (var item in Array(obj, "covered", origin))
        {
            var cell = item?.GetValue<int>() ?? -1;
            if (cell < 0 || cell >= map.TotalCells)
            {
                throw new InvalidDataException($"coverage-bad:cell-out-of-range:{origin}: {cell.ToString(CultureInfo.InvariantCulture)}");
            }

            map._covered[cell] = true;
        }

        if (obj["undo"] is JsonArray undo)
        {
            foreach (var item in undo)
            {
                if (item is not JsonObject entry) throw new InvalidDataException($"coverage-bad:bad-json:{origin}: undo 里有非对象");
                var kindText = String(entry, "kind", origin);
                var kind = kindText switch
                {
                    "mark" => CoverageActionKind.Mark,
                    "reset" => CoverageActionKind.Reset,
                    _ => throw new InvalidDataException($"coverage-bad:unknown-kind:{origin}: {kindText}"),
                };

                var cells = new List<int>();
                foreach (var cellNode in Array(entry, "cells", origin))
                {
                    var cell = cellNode?.GetValue<int>() ?? -1;
                    if (cell < 0 || cell >= map.TotalCells)
                    {
                        throw new InvalidDataException($"coverage-bad:cell-out-of-range:{origin}: {cell.ToString(CultureInfo.InvariantCulture)}");
                    }

                    cells.Add(cell);
                }

                map._undo.Add(new UndoEntry(kind, String(entry, "dayKey", origin), cells.ToArray()));
            }
        }

        return map;
    }

    /// <summary>半径内的格序号；判据是格心落在半径内，边界一律用平方距离比较，避免开方的浮点抖动。</summary>
    private List<int> CellsWithin(Vec2 center, double radius)
    {
        var cells = new List<int>();
        if (radius <= 0) return cells;

        var size = CellSize;
        var minX = Math.Max(0, (int)Math.Floor((center.X - radius - OriginX) / size));
        var maxX = Math.Min(Width - 1, (int)Math.Floor((center.X + radius - OriginX) / size));
        var minZ = Math.Max(0, (int)Math.Floor((center.Y - radius - OriginZ) / size));
        var maxZ = Math.Min(Height - 1, (int)Math.Floor((center.Y + radius - OriginZ) / size));
        var limit = radius * radius;

        for (var cz = minZ; cz <= maxZ; cz++)
        {
            var dz = OriginZ + ((cz + 0.5) * size) - center.Y;
            for (var cx = minX; cx <= maxX; cx++)
            {
                var dx = OriginX + ((cx + 0.5) * size) - center.X;
                if ((dx * dx) + (dz * dz) <= limit) cells.Add((cz * Width) + cx);
            }
        }

        return cells;
    }

    private static JsonArray Array(JsonObject obj, string property, string origin) =>
        obj[property] as JsonArray ?? throw new InvalidDataException($"coverage-bad:bad-json:{origin}: 缺数组 {property}");

    private static string String(JsonObject obj, string property, string origin) =>
        obj[property] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : throw new InvalidDataException($"coverage-bad:bad-json:{origin}: 缺字符串 {property}");

    private static int Int(JsonObject obj, string property, string origin) =>
        obj[property] is JsonValue value && value.TryGetValue<int>(out var number)
            ? number
            : throw new InvalidDataException($"coverage-bad:bad-json:{origin}: 缺整数 {property}");

    private static double Number(JsonObject obj, string property, string origin) =>
        obj[property] is JsonValue value && value.TryGetValue<double>(out var number)
            ? number
            : throw new InvalidDataException($"coverage-bad:bad-json:{origin}: 缺数字 {property}");

    /// <summary>一次可撤销的动作。<c>Cells</c> 对标记是「本次新点亮的格」，对重置是「被清掉的格」。</summary>
    private sealed record UndoEntry(CoverageActionKind Kind, string DayKey, int[] Cells);
}
