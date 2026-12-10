using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace XingYuan.Core.Maps;

/// <summary>
/// 一条自定义路线：站点序列 + 名称 + 所属地图，可存成 JSON 文件，也可压成一串分享码。
/// 纯数据与纯函数，不依赖 UI，也不碰任何网络。
/// </summary>
/// <remarks>
/// 分享码格式：<c>XRL1.&lt;base64url(deflate(紧凑 JSON))&gt;.&lt;fnv1a32 八位十六进制&gt;</c>。
/// 前缀带版本号，将来改结构就升到 <c>XRL2</c>，老码仍能按老版本读。
/// 所有失败路径都 fail-closed 并给出中文原因，绝不半截还原。
/// </remarks>
public sealed record MapRouteFile(int Schema, string Name, string MapId, IReadOnlyList<MapRouteStop> Stops)
{
    /// <summary>当前写出的版本号。</summary>
    public const int CurrentSchema = 1;

    /// <summary>站点上限：再多就没法在聊天软件里贴，也防止恶意码把内存撑爆。</summary>
    public const int MaxStops = 500;

    /// <summary>分享码前缀（含点）。</summary>
    public const string SharePrefix = "XRL1.";

    /// <summary>路线没起名时的默认名。</summary>
    public const string DefaultName = "未命名路线";

    /// <summary>站点没名字时的默认名。</summary>
    public const string DefaultStopName = "未命名点位";

    /// <summary>
    /// 组装一条路线并校验：至少一站、地图编号非空、坐标必须是有限数、站点不超过上限。
    /// </summary>
    public static bool TryCreate(
        string? name,
        string? mapId,
        IEnumerable<MapRouteStop>? stops,
        out MapRouteFile? route,
        out string reason)
    {
        route = null;
        var cleanName = string.IsNullOrWhiteSpace(name) ? DefaultName : name.Trim();
        var cleanMap = (mapId ?? string.Empty).Trim();
        var list = new List<MapRouteStop>();
        if (stops is not null)
        {
            foreach (var stop in stops)
            {
                if (stop is null)
                {
                    continue;
                }

                if (!double.IsFinite(stop.WorldX) || !double.IsFinite(stop.WorldZ))
                {
                    reason = "站点坐标不是有效数字";
                    return false;
                }

                var stopName = string.IsNullOrWhiteSpace(stop.Name) ? DefaultStopName : stop.Name.Trim();
                list.Add(stop with { Name = stopName });
                if (list.Count > MaxStops)
                {
                    reason = $"站点太多（上限 {MaxStops} 个）";
                    return false;
                }
            }
        }

        if (list.Count == 0)
        {
            reason = "路线里还没有站点";
            return false;
        }

        if (cleanMap.Length == 0)
        {
            reason = "路线没写地图编号";
            return false;
        }

        route = new MapRouteFile(CurrentSchema, cleanName, cleanMap, list);
        reason = string.Empty;
        return true;
    }

    /// <summary>序列化成两空格缩进的 JSON（人能看懂，也方便贴到文档里）。</summary>
    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, IndentSize = 2, NewLine = "\n" }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schema", Schema);
            writer.WriteString("name", Name);
            writer.WriteString("mapId", MapId);
            writer.WriteStartArray("stops");
            foreach (var stop in Stops)
            {
                writer.WriteStartObject();
                writer.WriteString("markerId", stop.MarkerId);
                writer.WriteString("name", stop.Name);
                writer.WriteNumber("worldX", stop.WorldX);
                writer.WriteNumber("worldZ", stop.WorldZ);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>读回 JSON；版本更新、缺字段、站点超限都返回中文原因。</summary>
    public static bool TryParseJson(string? json, out MapRouteFile? route, out string reason)
    {
        route = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            reason = "路线文件是空的";
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            reason = "内容不是有效的路线 JSON";
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                reason = "路线文件最外层应该是一个对象";
                return false;
            }

            if (!root.TryGetProperty("schema", out var schemaElement) || !schemaElement.TryGetInt32(out var schema))
            {
                reason = "路线文件没有写版本号";
                return false;
            }

            if (schema > CurrentSchema)
            {
                reason = $"路线版本 {schema} 比本软件新，请先升级";
                return false;
            }

            if (schema < 1)
            {
                reason = $"路线版本 {schema} 不合法";
                return false;
            }

            var name = root.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
                ? nameElement.GetString()
                : null;
            var mapId = root.TryGetProperty("mapId", out var mapElement) && mapElement.ValueKind == JsonValueKind.String
                ? mapElement.GetString()
                : null;

            var stops = new List<MapRouteStop>();
            if (root.TryGetProperty("stops", out var stopsElement))
            {
                if (stopsElement.ValueKind != JsonValueKind.Array)
                {
                    reason = "路线里的站点应该是数组";
                    return false;
                }

                foreach (var item in stopsElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        reason = "路线里的站点每一项都应该是对象";
                        return false;
                    }

                    var markerId = item.TryGetProperty("markerId", out var idElement) && idElement.ValueKind == JsonValueKind.String
                        ? idElement.GetString() ?? string.Empty
                        : string.Empty;
                    var stopName = item.TryGetProperty("name", out var stopNameElement) && stopNameElement.ValueKind == JsonValueKind.String
                        ? stopNameElement.GetString() ?? string.Empty
                        : string.Empty;
                    if (!item.TryGetProperty("worldX", out var xElement) || !xElement.TryGetDouble(out var worldX))
                    {
                        reason = "站点缺少世界坐标（东西向）";
                        return false;
                    }

                    if (!item.TryGetProperty("worldZ", out var zElement) || !zElement.TryGetDouble(out var worldZ))
                    {
                        reason = "站点缺少世界坐标（南北向）";
                        return false;
                    }

                    stops.Add(new MapRouteStop(markerId, stopName, worldX, worldZ));
                }
            }

            return TryCreate(name, mapId, stops, out route, out reason);
        }
    }

    /// <summary>压成一串分享码。</summary>
    public string ToShareCode()
    {
        var payload = Encoding.UTF8.GetBytes(ToJson());
        return SharePrefix + Base64UrlEncode(Deflate(payload)) + "." + Checksum(payload);
    }

    /// <summary>从分享码还原；空、前缀不对、解压失败、校验不过都给中文原因。</summary>
    public static bool TryDecodeShareCode(string? code, out MapRouteFile? route, out string reason)
    {
        route = null;
        var text = (code ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            reason = "分享码是空的";
            return false;
        }

        if (!text.StartsWith(SharePrefix, StringComparison.Ordinal))
        {
            reason = "这不是星原路线的分享码（格式前缀不对）";
            return false;
        }

        var body = text[SharePrefix.Length..];
        var dot = body.LastIndexOf('.');
        if (dot <= 0 || dot == body.Length - 1)
        {
            reason = "分享码不完整（缺少校验位）";
            return false;
        }

        var payloadPart = body[..dot];
        var checksumPart = body[(dot + 1)..];
        byte[] compressed;
        try
        {
            compressed = Base64UrlDecode(payloadPart);
        }
        catch (FormatException)
        {
            reason = "分享码内容损坏（不是有效的编码）";
            return false;
        }

        byte[] json;
        try
        {
            json = Inflate(compressed);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
        {
            reason = "分享码内容损坏（解压失败）";
            return false;
        }

        if (!string.Equals(Checksum(json), checksumPart, StringComparison.OrdinalIgnoreCase))
        {
            reason = "分享码校验不通过（可能被截断或改过）";
            return false;
        }

        return TryParseJson(Encoding.UTF8.GetString(json), out route, out reason);
    }

    /// <summary>存成文件（自动建目录，UTF-8 无 BOM，LF）。</summary>
    public bool TrySaveFile(string path, out string reason)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(path, ToJson(), new UTF8Encoding(false));
            reason = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            reason = "写不进去：路径不可写或磁盘已满";
            return false;
        }
    }

    /// <summary>从文件读回。</summary>
    public static bool TryLoadFile(string path, out MapRouteFile? route, out string reason)
    {
        route = null;
        string text;
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            reason = "读不到这个文件：可能被占用或没有权限";
            return false;
        }

        return TryParseJson(text, out route, out reason);
    }

    /// <summary>FNV-1a 32 位校验，输出八位小写十六进制。</summary>
    internal static string Checksum(ReadOnlySpan<byte> data)
    {
        const uint offset = 2166136261;
        const uint prime = 16777619;
        var hash = offset;
        foreach (var b in data)
        {
            hash ^= b;
            hash *= prime;
        }

        return hash.ToString("x8");
    }

    private static byte[] Deflate(byte[] data)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, true))
        {
            deflate.Write(data, 0, data.Length);
        }

        return output.ToArray();
    }

    private static byte[] Inflate(byte[] data)
    {
        using var input = new MemoryStream(data);
        using var inflate = new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        inflate.CopyTo(output);
        return output.ToArray();
    }

    private static string Base64UrlEncode(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2:
                padded += "==";
                break;
            case 3:
                padded += "=";
                break;
            case 1:
                throw new FormatException("base64url 长度不合法");
        }

        return Convert.FromBase64String(padded);
    }
}
