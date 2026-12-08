using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace XingYuan.Core.Maps;

/// <summary>meta.json 里单张地图的原始条目。</summary>
public sealed class MapMetaEntry
{
    public string Name { get; set; } = "";
    /// <summary>地图边长（像素）。坐标归一化以它为分母。</summary>
    public int Size { get; set; }
    /// <summary>第一阶段使用的整图（相对 maps 目录）。</summary>
    public string File { get; set; } = "";
    /// <summary>点位 JSON（相对 maps 目录）。</summary>
    public string Markers { get; set; } = "";
    public MapMatchInfo? Match { get; set; }
    public MapDisplayInfo? Display { get; set; }
}

public sealed class MapMatchInfo
{
    public string File { get; set; } = "";
    public int Size { get; set; }
    public string Hash { get; set; } = "";
}

public sealed class MapDisplayInfo
{
    /// <summary>瓦片根目录（相对 maps 目录），第一阶段不使用。</summary>
    public string Root { get; set; } = "";
    public string Hash { get; set; } = "";
    public int TileSize { get; set; }
    public int Levels { get; set; }
    public int Grid { get; set; }
    public string Source { get; set; } = "";
}

/// <summary>地图上的一个点位（传送点、宝箱、阅读点……）。</summary>
public sealed class MapMarker
{
    public int Id { get; set; }
    /// <summary>分类 id（对应 categories.json 的 id）。</summary>
    public int T { get; set; }
    /// <summary>子分类 id（0 表示没有子分类）。</summary>
    public int Sub { get; set; }
    /// <summary>图标/条目变体，原始数据字段，界面不需要解释。</summary>
    public int It { get; set; }
    /// <summary>地图像素坐标。</summary>
    public double X { get; set; }
    public double Y { get; set; }
    /// <summary>名称。</summary>
    public string N { get; set; } = "";
    public string Icon { get; set; } = "";
    /// <summary>描述（可能为空）。</summary>
    public string D { get; set; } = "";
    /// <summary>稳定标识（如 transfer.1000001）。</summary>
    public string Sid { get; set; } = "";
    /// <summary>世界坐标，只用于展示，不参与地图换算。</summary>
    public double? Wx { get; set; }
    public double? Wz { get; set; }
    /// <summary>部分点位带层级/分组信息，原始数据字段。</summary>
    public int? Ly { get; set; }
    public int? Lg { get; set; }
    /// <summary>入口/出口等第二坐标（存在时才用）。</summary>
    public double? Ex { get; set; }
    public double? Ey { get; set; }
}

/// <summary>路线折线上的一个点：[x, y, markerId]。</summary>
/// <remarks>markerId 可能为负：原始数据用它表示"从该点位出发"，这里原样保留不做解释。</remarks>
[JsonConverter(typeof(MapLinePointConverter))]
public readonly struct MapLinePoint
{
    public MapLinePoint(double x, double y, int markerId)
    {
        X = x;
        Y = y;
        MarkerId = markerId;
    }

    public double X { get; }
    public double Y { get; }
    public int MarkerId { get; }
}

/// <summary>把 <c>[x, y, markerId]</c> 三元数组读成 <see cref="MapLinePoint"/>。</summary>
public sealed class MapLinePointConverter : JsonConverter<MapLinePoint>
{
    public override MapLinePoint Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("路线折线点必须是 [x, y, markerId] 数组");

        double x = 0, y = 0;
        int id = 0;
        int index = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.Number) continue;
            switch (index)
            {
                case 0: x = reader.GetDouble(); break;
                case 1: y = reader.GetDouble(); break;
                case 2: id = (int)reader.GetDouble(); break;
            }
            index++;
        }
        return new MapLinePoint(x, y, id);
    }

    public override void Write(Utf8JsonWriter writer, MapLinePoint value, JsonSerializerOptions options)
        => throw new NotSupportedException("地图资产只读，不支持序列化");
}

/// <summary>路线里的一段（按区域拆分）。</summary>
public sealed class MapRouteSegment
{
    /// <summary>区域标识（原始数据是字符串，可能是 "0"、"1" 或 "starvein"）。</summary>
    public string Region { get; set; } = "";
    public string Name { get; set; } = "";
    public string Color { get; set; } = "";
    public int[] MarkerIds { get; set; } = Array.Empty<int>();
    public int[] Order { get; set; } = Array.Empty<int>();
    /// <summary>起点点位 id；部分段没有起点（原始数据为 null）。</summary>
    public int? Start { get; set; }
    /// <summary>途经点；原始数据里存在 null 占位，所以必须是可空数组。</summary>
    public int?[] Vias { get; set; } = Array.Empty<int?>();
    /// <summary>折线：每条折线是一串 <c>[x, y, markerId]</c>。</summary>
    public MapLinePoint[][] Lines { get; set; } = Array.Empty<MapLinePoint[]>();
    public bool Dashed { get; set; }
}

/// <summary>routes.json 里的一条路线。</summary>
public sealed class MapRoute
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Color { get; set; } = "";
    public string Icon { get; set; } = "";
    public string Desc { get; set; } = "";
    /// <summary>路线总点数（跨地图）。</summary>
    public int Count { get; set; }
    /// <summary>每张地图上的点数。</summary>
    public System.Collections.Generic.Dictionary<string, int> Counts { get; set; } = new();
    /// <summary>每张地图上的点位 id 列表。</summary>
    public System.Collections.Generic.Dictionary<string, int[]> Markers { get; set; } = new();
    /// <summary>每张地图上的折线段。</summary>
    public System.Collections.Generic.Dictionary<string, MapRouteSegment[]> Segs { get; set; } = new();

    /// <summary>这条路线在指定地图上的点数（地图 key 不存在时为 0）。</summary>
    public int CountOn(string mapKey) =>
        Counts.TryGetValue(mapKey, out int n) ? n : 0;

    /// <summary>这条路线在指定地图上的折线段（地图 key 不存在时返回空数组）。</summary>
    public MapRouteSegment[] SegsOn(string mapKey) =>
        Segs.TryGetValue(mapKey, out var segs) ? segs : Array.Empty<MapRouteSegment>();

    /// <summary>这条路线在指定地图上的点位 id（地图 key 不存在时返回空数组）。</summary>
    public int[] MarkersOn(string mapKey) =>
        Markers.TryGetValue(mapKey, out var ids) ? ids : Array.Empty<int>();
}

public sealed class MapSubCategory
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Icon { get; set; } = "";
}

public sealed class MapCategory
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Icon { get; set; } = "";
    public bool Explored { get; set; }
    public MapSubCategory[] Subcategories { get; set; } = Array.Empty<MapSubCategory>();
}

/// <summary>地名标注（区域名 / 小区域名）。</summary>
public sealed class MapPlace
{
    /// <summary>areaLabel 或 miniArea。</summary>
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>所属地图 key（数字）。</summary>
    public int Scene { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double Zoom { get; set; }
}

public sealed class MapDifficulty
{
    public System.Collections.Generic.Dictionary<string, string> Names { get; set; } = new();
    public System.Collections.Generic.Dictionary<string, int[]> Tiers { get; set; } = new();
}

/// <summary>对外暴露的一张地图：已经过白名单与路径校验，可直接给界面用。</summary>
public sealed class MapInfo
{
    public MapInfo(string key, string name, int size, string imagePath, string markersPath, string imageHash)
    {
        Key = key;
        Name = name;
        Size = size;
        ImagePath = imagePath;
        MarkersPath = markersPath;
        ImageHash = imageHash;
    }

    /// <summary>地图 key（纯数字，如 "100"）。</summary>
    public string Key { get; }
    public string Name { get; }
    /// <summary>地图边长（像素），坐标归一化的分母。</summary>
    public int Size { get; }
    /// <summary>整图绝对路径（已校验落在 maps 目录内）。</summary>
    public string ImagePath { get; }
    /// <summary>点位 JSON 绝对路径（已校验落在 maps 目录内）。</summary>
    public string MarkersPath { get; }
    /// <summary>meta.json 里记录的整图 hash，用于发布清单核对。</summary>
    public string ImageHash { get; }

    public bool HasImage => System.IO.File.Exists(ImagePath);
    public bool HasMarkers => System.IO.File.Exists(MarkersPath);
}
