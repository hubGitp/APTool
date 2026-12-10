using System.Globalization;
using System.Text.Json.Nodes;

namespace XingYuan.Core.Maps;

/// <summary>
/// 瓦片底图规格：一张地图按 <see cref="Grid"/>×<see cref="Grid"/> 切片，共 <see cref="Levels"/> 级。
/// level 0 最清晰（单张 <see cref="TileSize"/> 见方），每升一级边长减半；每张瓦片覆盖的地图像素恒为
/// <c>TileSize * Grid / Grid</c>，也就是「每格固定覆盖 MapSizeAt(0)/Grid 个地图像素」，所以换级不掉位置。
/// </summary>
public sealed record MapTileSet(string Root, int TileSize, int Levels, int Grid)
{
    /// <summary>当前支持的最大级数：再多也没有意义，底图本身只有一档原图。</summary>
    public const int MaxLevels = 6;

    /// <summary>单张瓦片最多覆盖的地图边长上限，用来挡住乱填的规格。</summary>
    public const int MaxGrid = 32;

    /// <summary>第 <paramref name="level"/> 级单张瓦片的像素边长。</summary>
    public int TileSizeAt(int level) => TileSize >> Math.Clamp(level, 0, Levels - 1);

    /// <summary>第 <paramref name="level"/> 级拼起来的地图边长（像素）。</summary>
    public int MapSizeAt(int level) => TileSizeAt(level) * Grid;

    /// <summary>每张瓦片覆盖的地图像素边长：与级数无关。</summary>
    public int Coverage => TileSize;

    public bool IsValid =>
        !string.IsNullOrWhiteSpace(Root)
        && TileSize > 0
        && Grid > 0
        && Grid <= MaxGrid
        && Levels > 0
        && Levels <= MaxLevels
        && TileSizeAt(Levels - 1) > 0;

    /// <summary>瓦片文件的相对路径：<c>&lt;Root&gt;/&lt;level&gt;/&lt;row&gt;_&lt;col&gt;.jpg</c>。</summary>
    public string TilePath(int level, int row, int col) => string.Create(
        CultureInfo.InvariantCulture, $"{Root}/{level}/{row}_{col}.jpg");

    /// <summary>把 <see cref="Root"/> 换成正斜杠并去掉首尾斜杠，方便与工作目录拼路径。</summary>
    public MapTileSet Normalize() => this with
    {
        Root = (Root ?? string.Empty).Replace('\\', '/').Trim().TrimStart('/').TrimEnd('/'),
    };

    public JsonObject ToJson() => new()
    {
        ["root"] = Root,
        ["tileSize"] = TileSize,
        ["levels"] = Levels,
        ["grid"] = Grid,
    };

    /// <summary>宽容读取：缺字段或数值不合理都返回 false 并给出中文原因，不抛。</summary>
    public static bool TryParse(JsonNode? node, out MapTileSet tiles, out string reason)
    {
        tiles = new MapTileSet(string.Empty, 0, 0, 0);
        reason = "tiles-missing";
        if (node is not JsonObject obj)
        {
            return false;
        }

        var root = obj["root"]?.GetValue<string>();
        var tileSize = ReadInt(obj, "tileSize");
        var levels = ReadInt(obj, "levels");
        var grid = ReadInt(obj, "grid");
        var parsed = new MapTileSet(root ?? string.Empty, tileSize, levels, grid).Normalize();
        if (!parsed.IsValid)
        {
            reason = "tiles-invalid";
            return false;
        }

        tiles = parsed;
        reason = string.Empty;
        return true;
    }

    private static int ReadInt(JsonObject obj, string key)
    {
        if (obj[key] is not JsonValue value)
        {
            return 0;
        }

        if (value.TryGetValue<int>(out var number))
        {
            return number;
        }

        return value.TryGetValue<double>(out var real) ? (int)Math.Round(real) : 0;
    }

    public override string ToString() => string.Create(
        CultureInfo.InvariantCulture, $"{Root} {Grid}x{Grid} levels={Levels} tile={TileSize}");
}
