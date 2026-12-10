using System.Text;
using System.Text.Json;

namespace XingYuan.Core.Maps;

/// <summary>解法类型：探索挑战点位、祭坛石柱、推箱解谜。</summary>
public enum MapSolveKind
{
    /// <summary>探索挑战：站到指定格子完成拍照、点亮等动作。</summary>
    Challenge,

    /// <summary>祭坛石柱：按顺序转动石柱。</summary>
    Altar,

    /// <summary>推箱解谜：把箱子推到目标格。</summary>
    Pushbox,
}

/// <summary>解法类型的解析、落盘键名与中文名。</summary>
public static class MapSolveKinds
{
    /// <summary>把 JSON 里的类型键解析成枚举；不认识的一律拒绝。</summary>
    public static bool TryParse(string? text, out MapSolveKind kind)
    {
        kind = MapSolveKind.Challenge;
        switch ((text ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "challenge":
                kind = MapSolveKind.Challenge;
                return true;
            case "altar":
                kind = MapSolveKind.Altar;
                return true;
            case "pushbox":
                kind = MapSolveKind.Pushbox;
                return true;
            default:
                return false;
        }
    }

    /// <summary>枚举对应的落盘键名。</summary>
    public static string ToKey(MapSolveKind kind) => kind switch
    {
        MapSolveKind.Altar => "altar",
        MapSolveKind.Pushbox => "pushbox",
        _ => "challenge",
    };

    /// <summary>枚举对应的界面中文名。</summary>
    public static string ToChinese(MapSolveKind kind) => kind switch
    {
        MapSolveKind.Altar => "祭坛石柱",
        MapSolveKind.Pushbox => "推箱解谜",
        _ => "探索挑战",
    };
}

/// <summary>
/// 一张解法方格图。每行等宽，字符含义见 <see cref="MapSolveGrid"/> 的说明。
/// </summary>
/// <remarks>
/// 允许的字符：<c>.</c> 空地、<c>#</c> 障碍、<c>S</c> 起点、<c>G</c> 目标格、<c>X</c> 亮点、
/// <c>O</c> 箱子、<c>P</c> 石柱，以及 <c>1</c>~<c>9</c> 序号格。
/// </remarks>
public sealed class MapSolveGrid
{
    /// <summary>方格图边长上限，防止恶意数据把界面撑爆。</summary>
    public const int MaxSide = 64;

    private const string AllowedChars = ".#SGXOP123456789";

    private readonly char[][] _rows;

    private MapSolveGrid(char[][] rows, int width)
    {
        _rows = rows;
        Width = width;
    }

    /// <summary>列数。</summary>
    public int Width { get; }

    /// <summary>行数。</summary>
    public int Height => _rows.Length;

    /// <summary>取第 <paramref name="row"/> 行第 <paramref name="col"/> 列的字符；越界返回空格。</summary>
    public char At(int col, int row)
    {
        if (row < 0 || row >= _rows.Length || col < 0 || col >= Width)
        {
            return ' ';
        }

        return _rows[row][col];
    }

    /// <summary>第 <paramref name="row"/> 行的原始文本。</summary>
    public string RowText(int row) => row < 0 || row >= _rows.Length ? string.Empty : new string(_rows[row]);

    /// <summary>
    /// 校验并生成方格图：至少一行、行列都在上限内、每行等宽、只用允许的字符。
    /// </summary>
    public static bool TryCreate(IEnumerable<string?>? rows, out MapSolveGrid? grid, out string reason)
    {
        grid = null;
        var list = new List<string>();
        if (rows is not null)
        {
            foreach (var row in rows)
            {
                list.Add(row ?? string.Empty);
            }
        }

        if (list.Count == 0)
        {
            reason = "方格图是空的";
            return false;
        }

        if (list.Count > MaxSide)
        {
            reason = $"方格图行数超过 {MaxSide} 行";
            return false;
        }

        var width = list[0].Length;
        if (width == 0)
        {
            reason = "方格图第一行是空的";
            return false;
        }

        if (width > MaxSide)
        {
            reason = $"方格图列数超过 {MaxSide} 列";
            return false;
        }

        for (var i = 0; i < list.Count; i++)
        {
            var row = list[i];
            if (row.Length != width)
            {
                reason = $"方格图第 {i + 1} 行的宽度和第 1 行不一致";
                return false;
            }

            foreach (var c in row)
            {
                if (AllowedChars.IndexOf(c) < 0)
                {
                    reason = $"方格图第 {i + 1} 行出现了不认识的符号「{c}」";
                    return false;
                }
            }
        }

        var gridRows = new char[list.Count][];
        for (var i = 0; i < list.Count; i++)
        {
            gridRows[i] = list[i].ToCharArray();
        }

        grid = new MapSolveGrid(gridRows, width);
        reason = string.Empty;
        return true;
    }
}

/// <summary>解法里带序号的站点：先去哪一格、后去哪一格。</summary>
/// <param name="Label">显示在方格里的序号文字，例如 1、2、三。</param>
/// <param name="Col">列号，从 0 起。</param>
/// <param name="Row">行号，从 0 起。</param>
public sealed record MapSolveStep(string Label, int Col, int Row);

/// <summary>一个点位的一条解法。</summary>
/// <param name="PointId">关联的点位编号。</param>
/// <param name="Kind">解法类型。</param>
/// <param name="Title">解法标题，界面卡片抬头用。</param>
/// <param name="Note">一句话说明，可为空。</param>
/// <param name="Grid">方格图。</param>
/// <param name="Steps">有序站点，可为空（只有图没有序号）。</param>
public sealed record MapSolveEntry(
    string PointId,
    MapSolveKind Kind,
    string Title,
    string Note,
    MapSolveGrid Grid,
    IReadOnlyList<MapSolveStep> Steps)
{
    /// <summary>类型的界面中文名。</summary>
    public string KindName => MapSolveKinds.ToChinese(Kind);
}

/// <summary>
/// 一张地图的解法全集，对应 <c>data/map/solves/&lt;地图&gt;.json</c>。
/// 纯数据与纯函数，不依赖 UI，也不碰网络。
/// </summary>
/// <remarks>
/// 只学「详情里画解法图」这个机制，格式自定：一格图 + 一串序号足够说明先去哪后去哪，
/// 因此不存视角角、不存跳格，也不与任何第三方数据的字段对齐。
/// 所有失败路径都 fail-closed 并给出中文原因，绝不画半张图。
/// </remarks>
public sealed record MapSolveBook(
    int Schema,
    string MapId,
    string Source,
    IReadOnlyList<MapSolveEntry> Solves)
{
    /// <summary>当前写出的版本号。</summary>
    public const int CurrentSchema = 1;

    /// <summary>一张地图的解法条数上限。</summary>
    public const int MaxSolves = 500;

    /// <summary>解法条数。</summary>
    public int Count => Solves.Count;

    /// <summary>按点位编号找解法；没有就返回 null，界面据此不显示卡片。</summary>
    public MapSolveEntry? Find(string? pointId)
    {
        var id = (pointId ?? string.Empty).Trim();
        if (id.Length == 0)
        {
            return null;
        }

        foreach (var solve in Solves)
        {
            if (string.Equals(solve.PointId, id, StringComparison.Ordinal))
            {
                return solve;
            }
        }

        return null;
    }

    /// <summary>解析解法文件；任何一处不合法都整份拒绝。</summary>
    public static bool TryParseJson(string? json, out MapSolveBook? book, out string reason)
    {
        book = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            reason = "解法文件是空的";
            return false;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            reason = $"解法文件不是有效的 JSON：{ex.Message}";
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                reason = "解法文件的根不是对象";
                return false;
            }

            if (!root.TryGetProperty("schema", out var schemaElement) ||
                schemaElement.ValueKind != JsonValueKind.Number ||
                !schemaElement.TryGetInt32(out var schema))
            {
                reason = "解法文件缺少版本号";
                return false;
            }

            if (schema < 1)
            {
                reason = "解法文件版本号无效";
                return false;
            }

            if (schema > CurrentSchema)
            {
                reason = $"解法文件版本太新（{schema}），请升级软件后再读";
                return false;
            }

            var mapId = ReadString(root, "mapId");
            if (mapId.Length == 0)
            {
                reason = "解法文件缺少地图编号";
                return false;
            }

            if (!root.TryGetProperty("solves", out var solvesElement) ||
                solvesElement.ValueKind != JsonValueKind.Array)
            {
                reason = "解法文件缺少解法列表";
                return false;
            }

            var solves = new List<MapSolveEntry>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var index = 0;
            foreach (var item in solvesElement.EnumerateArray())
            {
                index++;
                if (!TryParseEntry(item, index, out var entry, out reason))
                {
                    return false;
                }

                if (!seen.Add(entry!.PointId))
                {
                    reason = $"点位「{entry.PointId}」重复出现了两条解法";
                    return false;
                }

                solves.Add(entry);
                if (solves.Count > MaxSolves)
                {
                    reason = $"解法条数超过 {MaxSolves} 条上限";
                    return false;
                }
            }

            if (solves.Count == 0)
            {
                reason = "解法文件里一条解法都没有";
                return false;
            }

            book = new MapSolveBook(schema, mapId, ReadString(root, "source"), solves);
            reason = string.Empty;
            return true;
        }
    }

    /// <summary>从磁盘读解法文件，统一按 UTF-8 解码。</summary>
    public static bool TryLoadFile(string? path, out MapSolveBook? book, out string reason)
    {
        book = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            reason = "没有指定解法文件路径";
            return false;
        }

        string text;
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (FileNotFoundException)
        {
            reason = "找不到解法文件";
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            reason = "找不到解法文件所在的目录";
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = $"读不到解法文件：{ex.Message}";
            return false;
        }

        return TryParseJson(text, out book, out reason);
    }

    private static bool TryParseEntry(JsonElement item, int index, out MapSolveEntry? entry, out string reason)
    {
        entry = null;
        if (item.ValueKind != JsonValueKind.Object)
        {
            reason = $"第 {index} 条解法不是对象";
            return false;
        }

        var pointId = ReadString(item, "pointId");
        if (pointId.Length == 0)
        {
            reason = $"第 {index} 条解法缺少点位编号";
            return false;
        }

        var kindText = ReadString(item, "kind");
        if (!MapSolveKinds.TryParse(kindText, out var kind))
        {
            reason = $"第 {index} 条解法的类型不认识：「{kindText}」";
            return false;
        }

        if (!item.TryGetProperty("grid", out var gridElement) || gridElement.ValueKind != JsonValueKind.Object)
        {
            reason = $"点位「{pointId}」的解法缺少方格图";
            return false;
        }

        if (!gridElement.TryGetProperty("rows", out var rowsElement) || rowsElement.ValueKind != JsonValueKind.Array)
        {
            reason = $"点位「{pointId}」的方格图缺少 rows";
            return false;
        }

        var rows = new List<string?>();
        foreach (var rowElement in rowsElement.EnumerateArray())
        {
            if (rowElement.ValueKind != JsonValueKind.String)
            {
                reason = $"点位「{pointId}」的方格图有不是文字的行";
                return false;
            }

            rows.Add(rowElement.GetString());
        }

        if (!MapSolveGrid.TryCreate(rows, out var grid, out reason))
        {
            reason = $"点位「{pointId}」：{reason}";
            return false;
        }

        var steps = new List<MapSolveStep>();
        if (item.TryGetProperty("steps", out var stepsElement) && stepsElement.ValueKind != JsonValueKind.Null)
        {
            if (stepsElement.ValueKind != JsonValueKind.Array)
            {
                reason = $"点位「{pointId}」的 steps 不是数组";
                return false;
            }

            foreach (var stepElement in stepsElement.EnumerateArray())
            {
                if (stepElement.ValueKind != JsonValueKind.Object)
                {
                    reason = $"点位「{pointId}」的站点不是对象";
                    return false;
                }

                if (!stepElement.TryGetProperty("col", out var colElement) ||
                    colElement.ValueKind != JsonValueKind.Number ||
                    !colElement.TryGetInt32(out var col))
                {
                    reason = $"点位「{pointId}」的站点缺少列号";
                    return false;
                }

                if (!stepElement.TryGetProperty("row", out var rowElement) ||
                    rowElement.ValueKind != JsonValueKind.Number ||
                    !rowElement.TryGetInt32(out var row))
                {
                    reason = $"点位「{pointId}」的站点缺少行号";
                    return false;
                }

                if (col < 0 || col >= grid!.Width || row < 0 || row >= grid.Height)
                {
                    reason = $"点位「{pointId}」的站点（{col},{row}）超出方格图";
                    return false;
                }

                var label = ReadString(stepElement, "label");
                if (label.Length == 0)
                {
                    label = (steps.Count + 1).ToString();
                }

                if (label.Length > 6)
                {
                    reason = $"点位「{pointId}」的站点序号太长";
                    return false;
                }

                steps.Add(new MapSolveStep(label, col, row));
            }
        }

        var title = ReadString(item, "title");
        if (title.Length == 0)
        {
            title = MapSolveKinds.ToChinese(kind);
        }

        entry = new MapSolveEntry(pointId, kind, title, ReadString(item, "note"), grid!, steps);
        reason = string.Empty;
        return true;
    }

    private static string ReadString(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
        {
            return string.Empty;
        }

        return (element.GetString() ?? string.Empty).Trim();
    }
}
