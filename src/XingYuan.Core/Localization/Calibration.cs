using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XingYuan.Core.Localization;

/// <summary>
/// 段 1（1-8）全部具名失败原因。名字以 docs/计划-定位与传送全流程.md §4.5 为准，
/// 改字面量就不是同一份契约了：日志、状态快照、断言都按这些字符串对齐。
/// </summary>
public static class LocatorReasons
{
    public const string NotConfigured = "locator-not-configured";
    public const string CalibrationMissing = "calibration-missing";
    public const string CalibrationDrift = "calibration-drift";
    public const string CalibrationResidual = "calibration-residual-too-high";
    public const string CalibrationDegenerate = "calibration-degenerate";
    public const string AnchorMissing = "minimap-anchor-missing";
    public const string TooDark = "minimap-too-dark";
    public const string Occluded = "minimap-occluded";
    public const string NotInScene = "minimap-not-in-scene";
    public const string LowConfidence = "locator-low-confidence";
    public const string AmbiguousPeak = "locator-ambiguous-peak";
    public const string RoiOutOfFrame = "roi-out-of-frame";
    public const string SearchBudget = "locator-search-budget";

    /// <summary>具名原因一律带 <c>:detail</c> 尾巴，能定位到具体哪一条不合格（对应 §4.5 的 &lt;detail&gt; 写法）。</summary>
    public static string Detail(string reason, string detail) => $"{reason}:{detail}";

    /// <summary>去掉尾部的 detail，用于断言/聚合（台账里按基础名统计）。</summary>
    public static string Base(string? reason)
    {
        if (string.IsNullOrEmpty(reason)) return string.Empty;
        var i = reason.IndexOf(':');
        return i < 0 ? reason : reason[..i];
    }
}

/// <summary>
/// 标定里的一对「底图像素 ↔ 世界坐标」对照点。
/// 坐标系约定：世界 = (X, Z)，X 向东、Z 向南；底图像素 (u, v)，u 向右、v 向下。
/// 刻意不存 Vec2：<see cref="Vec2"/> 的第二个分量在导航里叫 Y，这里必须写明是 Z。
/// </summary>
public readonly record struct CalibrationAnchor(double U, double V, double WorldX, double WorldZ);

/// <summary>换标校验结论：Ok=false 时 <see cref="Reason"/> 是 §4.5 的具名字面量（可带 detail）。</summary>
public readonly record struct CalibrationCheck(bool Ok, string Reason, double MaxResidualMeters)
{
    public static CalibrationCheck Pass(double maxResidual) => new(true, string.Empty, maxResidual);
    public static CalibrationCheck Fail(string reason) => new(false, reason, 0);
}

/// <summary>
/// 小地图定位的坐标底座（§4.3）。一份标定把三件事钉死：
/// ① 底图灰度文件与它的 sha256；② 底图像素 ↔ 世界坐标的相似变换；③ 小地图圆盘在 1920×1080 里的矩形与覆盖米数。
/// 刻意不做拟合：锚点只用来「校核」变换，误差超阈值就 fail-closed，绝不拿锚点偷偷修正变换。
/// </summary>
public sealed record LocatorCalibration
{
    public const int SupportedSchema = 1;
    public const double DefaultMaxResidualMeters = 2.0;
    public const double DefaultDiscRatio = 0.86;
    public const double DefaultMetersPerPixel = 0.5;

    /// <summary>小地图圆盘在 1920×1080 参考坐标下的矩形（真机实测值，允许被标定文件覆盖）。</summary>
    public static readonly RectI DefaultMinimapRect = new(1650, 24, 236, 236);

    public int Schema { get; init; } = SupportedSchema;
    public string MapId { get; init; } = string.Empty;
    public string BasemapFile { get; init; } = string.Empty;
    public int BasemapWidth { get; init; }
    public int BasemapHeight { get; init; }
    public double BasemapPxPerM { get; init; }
    public string BasemapSha256 { get; init; } = string.Empty;
    /// <summary>底图中心对应的世界坐标。</summary>
    public double OriginX { get; init; }
    public double OriginZ { get; init; }
    /// <summary>底图相对世界轴向的旋转（度，逆时针为正）。0 = 底图 u 轴朝 +X、v 轴朝 +Z。</summary>
    public double RotationDegrees { get; init; }
    public RectI MinimapRect { get; init; } = DefaultMinimapRect;
    public double MinimapDiscRatio { get; init; } = DefaultDiscRatio;
    /// <summary>小地图每参考像素代表多少米（1920×1080 下的值，与分辨率无关）。</summary>
    public double MinimapMetersPerPixel { get; init; } = DefaultMetersPerPixel;
    public double MaxResidualMeters { get; init; } = DefaultMaxResidualMeters;
    public IReadOnlyList<CalibrationAnchor> Anchors { get; init; } = Array.Empty<CalibrationAnchor>();

    /// <summary>圆盘直径覆盖多少米。分辨率变了还是这个数，所以只跟参考矩形与米/像素有关。</summary>
    public double DiscDiameterMeters => MinimapRect.Width * MinimapMetersPerPixel;

    /// <summary>圆盘直径在底图上一共占多少像素；定位搜索的补丁尺寸就是它。</summary>
    public double DiscDiameterBasemapPx => DiscDiameterMeters * BasemapPxPerM;

    public bool IsUsable => BasemapPxPerM > 0 && BasemapWidth > 0 && BasemapHeight > 0 && MinimapMetersPerPixel > 0;

    /// <summary>底图像素 → 世界坐标。</summary>
    public Vec2 BasemapPixelToWorld(double u, double v)
    {
        var dx = (u - BasemapWidth * 0.5) / BasemapPxPerM;
        var dz = (v - BasemapHeight * 0.5) / BasemapPxPerM;
        var (sin, cos) = Math.SinCos(RotationDegrees * Math.PI / 180.0);
        return new Vec2(OriginX + dx * cos - dz * sin, OriginZ + dx * sin + dz * cos);
    }

    /// <summary>世界坐标 → 底图像素（<see cref="BasemapPixelToWorld"/> 的逆变换）。</summary>
    public Vec2 WorldToBasemapPixel(double worldX, double worldZ)
    {
        var wx = worldX - OriginX;
        var wz = worldZ - OriginZ;
        var (sin, cos) = Math.SinCos(RotationDegrees * Math.PI / 180.0);
        var dx = wx * cos + wz * sin;
        var dz = -wx * sin + wz * cos;
        return new Vec2(dx * BasemapPxPerM + BasemapWidth * 0.5, dz * BasemapPxPerM + BasemapHeight * 0.5);
    }

    /// <summary>
    /// 校核标定本身：schema、退化变换、锚点残差。任一条不过就返回具名原因（fail-closed）。
    /// 顺序固定——先判结构再判数值，避免「除零得出的空残差」蒙混过关。
    /// </summary>
    public CalibrationCheck Validate()
    {
        if (Schema != SupportedSchema)
        {
            return CalibrationCheck.Fail(LocatorReasons.Detail(LocatorReasons.CalibrationDrift, $"schema={Schema}"));
        }

        if (!IsUsable || MinimapDiscRatio is <= 0 or > 1 || MinimapRect.Width < 32 || MinimapRect.Height < 32)
        {
            return CalibrationCheck.Fail(LocatorReasons.Detail(LocatorReasons.CalibrationDegenerate, "transform"));
        }

        if (Anchors.Count == 0)
        {
            // 没有锚点就没有校核手段：视为漂移，而不是「乐观通过」。
            return CalibrationCheck.Fail(LocatorReasons.Detail(LocatorReasons.CalibrationMissing, "anchors"));
        }

        if (Anchors.Count >= 3 && IsCollinear(Anchors))
        {
            // 共线锚点无法约束旋转，残差再小也说明不了问题。
            return CalibrationCheck.Fail(LocatorReasons.Detail(LocatorReasons.CalibrationDegenerate, "anchors-collinear"));
        }

        var max = 0.0;
        foreach (var anchor in Anchors)
        {
            var world = BasemapPixelToWorld(anchor.U, anchor.V);
            var error = Vec2.Distance(world, new Vec2(anchor.WorldX, anchor.WorldZ));
            if (error > max) max = error;
        }

        if (max > MaxResidualMeters)
        {
            var detail = max.ToString("F2", CultureInfo.InvariantCulture);
            return new CalibrationCheck(false, LocatorReasons.Detail(LocatorReasons.CalibrationResidual, detail), max);
        }

        return CalibrationCheck.Pass(max);
    }

    private static bool IsCollinear(IReadOnlyList<CalibrationAnchor> anchors)
    {
        var a = anchors[0];
        var b = anchors[0];
        var maxSpan = 0.0;
        foreach (var other in anchors)
        {
            var span = Vec2.Distance(new Vec2(a.U, a.V), new Vec2(other.U, other.V));
            if (span > maxSpan)
            {
                maxSpan = span;
                b = other;
            }
        }

        if (maxSpan < 1e-6) return true;
        var dir = new Vec2(b.U - a.U, b.V - a.V) * (1.0 / maxSpan);
        var farthest = 0.0;
        foreach (var other in anchors)
        {
            var p = new Vec2(other.U - a.U, other.V - a.V);
            var perpendicular = Math.Abs(Vec2.Cross(dir, p));
            if (perpendicular > farthest) farthest = perpendicular;
        }

        return farthest < maxSpan * 1e-3;
    }

    /// <summary>解析标定 JSON（字段名即契约，见 docs 与 tools/import_map_data.py 的同名输出）。</summary>
    public static LocatorCalibration Parse(string json)
    {
        var node = JsonNode.Parse(json) ?? throw new FormatException("calibration json is empty");
        var basemap = node["basemap"] ?? throw new FormatException("calibration.basemap is required");
        var world = node["world"] ?? throw new FormatException("calibration.world is required");
        var minimap = node["minimap"];

        var anchors = new List<CalibrationAnchor>();
        if (node["anchors"] is JsonArray array)
        {
            foreach (var item in array)
            {
                if (item is null) continue;
                anchors.Add(new CalibrationAnchor(
                    ReadDouble(item, "u"),
                    ReadDouble(item, "v"),
                    ReadDouble(item, "worldX"),
                    ReadDouble(item, "worldZ")));
            }
        }

        return new LocatorCalibration
        {
            Schema = (int)ReadDouble(node, "schema", SupportedSchema),
            MapId = node["mapId"]?.GetValue<string>() ?? string.Empty,
            BasemapFile = basemap["file"]?.GetValue<string>() ?? string.Empty,
            BasemapWidth = (int)ReadDouble(basemap, "width"),
            BasemapHeight = (int)ReadDouble(basemap, "height"),
            BasemapPxPerM = ReadDouble(basemap, "pxPerM"),
            BasemapSha256 = basemap["sha256"]?.GetValue<string>() ?? string.Empty,
            OriginX = ReadDouble(world, "originX"),
            OriginZ = ReadDouble(world, "originZ"),
            RotationDegrees = ReadDouble(world, "rotationDegrees"),
            MinimapRect = ReadRect(minimap) ?? DefaultMinimapRect,
            MinimapDiscRatio = minimap is null ? DefaultDiscRatio : ReadDouble(minimap, "discRatio", DefaultDiscRatio),
            MinimapMetersPerPixel = minimap is null ? DefaultMetersPerPixel : ReadDouble(minimap, "metersPerPixel", DefaultMetersPerPixel),
            MaxResidualMeters = ReadDouble(node, "maxResidualMeters", DefaultMaxResidualMeters),
            Anchors = anchors,
        };
    }

    /// <summary>读文件并解析。文件不存在/解析失败都返回具名原因，绝不抛给上层线程。</summary>
    public static bool TryLoad(string path, out LocatorCalibration? calibration, out string reason)
    {
        calibration = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            reason = LocatorReasons.Detail(LocatorReasons.CalibrationMissing, "file");
            return false;
        }

        try
        {
            calibration = Parse(File.ReadAllText(path));
            reason = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            reason = LocatorReasons.Detail(LocatorReasons.CalibrationMissing, "parse");
            return false;
        }
    }

    /// <summary>整份底图文件的 sha256（小写十六进制）。标定与文件必须对上，否则就是 <c>calibration-drift</c>。</summary>
    public static string Sha256Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static double ReadDouble(JsonNode node, string name, double fallback = double.NaN)
    {
        var child = node[name];
        var value = child is null ? fallback : child.GetValue<double>();
        if (!double.IsFinite(value)) throw new FormatException($"calibration.{name} must be finite");
        return value;
    }

    private static RectI? ReadRect(JsonNode? node)
    {
        if (node?["rect"] is not JsonArray rect || rect.Count != 4) return null;
        return new RectI(
            (int)rect[0]!.GetValue<double>(),
            (int)rect[1]!.GetValue<double>(),
            (int)rect[2]!.GetValue<double>(),
            (int)rect[3]!.GetValue<double>());
    }
}
