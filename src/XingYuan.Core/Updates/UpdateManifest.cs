using System.Text.Json;

namespace XingYuan.Core.Updates;

/// <summary>清单里的一行：相对路径、字节数、sha256（小写十六进制）。</summary>
public sealed record UpdateFile(string Path, long Size, string Sha256);

/// <summary>
/// 在线更新清单。格式是本仓库自有的（不搬第三方的字段）：
/// <c>schema</c> / <c>version</c> / <c>rootUrl</c> / <c>files[{path,size,sha256}]</c>。
///
/// 只在 Core 里做「这个清单能不能用」的判断，不碰网络也不碰磁盘写入：
/// 解析失败一律给一句中文原因，界面直接显示给用户，不需要二次翻译。
/// </summary>
public sealed class UpdateManifest
{
    /// <summary>本软件认识的清单版本。比它新的清单直接拒绝：猜字段名比拒绝更危险。</summary>
    public const int CurrentSchema = 1;

    /// <summary>一个清单最多列多少个文件：挡住把整盘目录当更新包的手滑。</summary>
    public const int MaxFiles = 5000;

    private const int MaxVersionLength = 40;
    private const int MaxPathLength = 200;
    private const int MaxRootUrlLength = 400;

    private UpdateManifest(int schema, string version, string rootUrl, IReadOnlyList<UpdateFile> files)
    {
        Schema = schema;
        Version = version;
        RootUrl = rootUrl;
        Files = files;
    }

    /// <summary>清单版本。</summary>
    public int Schema { get; }

    /// <summary>清单自称的版本号（显示用，不改本软件的程序集版本）。</summary>
    public string Version { get; }

    /// <summary>文件下载根地址：可以是 <c>http(s)://…</c>，也可以是本机目录；为空表示用清单所在目录。</summary>
    public string RootUrl { get; }

    /// <summary>清单里的全部文件（路径已校验、无重复）。</summary>
    public IReadOnlyList<UpdateFile> Files { get; }

    /// <summary>文件个数。</summary>
    public int Count => Files.Count;

    /// <summary>按相对路径找一行；找不到返回 null。</summary>
    public UpdateFile? Find(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        foreach (var file in Files)
        {
            if (string.Equals(file.Path, path, StringComparison.OrdinalIgnoreCase)) return file;
        }

        return null;
    }

    /// <summary>从文件读清单；读不到文件也走中文原因，不抛异常。</summary>
    public static bool TryLoadFile(string? path, out UpdateManifest? manifest, out string reason)
    {
        manifest = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            reason = "没有指定清单文件";
            return false;
        }

        string json;
        try
        {
            if (!File.Exists(path))
            {
                reason = "找不到更新清单文件";
                return false;
            }

            json = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = $"读不了更新清单：{ex.Message}";
            return false;
        }

        return TryParseJson(json, out manifest, out reason);
    }

    /// <summary>解析清单文本。任何一处不对都拒绝整份清单，不做「能读多少读多少」。</summary>
    public static bool TryParseJson(string? json, out UpdateManifest? manifest, out string reason)
    {
        manifest = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            reason = "更新清单是空的";
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            reason = "更新清单不是合法的 JSON";
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                reason = "更新清单的根节点不是对象";
                return false;
            }

            if (!root.TryGetProperty("schema", out var schemaNode) || schemaNode.ValueKind != JsonValueKind.Number
                || !schemaNode.TryGetInt32(out var schema))
            {
                reason = root.TryGetProperty("schema", out var raw) && raw.ValueKind != JsonValueKind.Number
                    ? "更新清单的 schema 不是数字"
                    : "更新清单缺少 schema";
                return false;
            }

            if (schema < 1)
            {
                reason = "更新清单的 schema 不合法";
                return false;
            }

            if (schema > CurrentSchema)
            {
                reason = $"更新清单来自更新的版本（schema {schema}），本软件只认 {CurrentSchema}";
                return false;
            }

            if (!DeskString(root, "version", MaxVersionLength, out var version, out var versionReason))
            {
                reason = versionReason;
                return false;
            }

            if (string.IsNullOrEmpty(version))
            {
                reason = "更新清单缺少版本号";
                return false;
            }

            // rootUrl 可以缺（表示「清单放在哪就从哪取文件」），给了就必须是像样的地址。
            var rootUrl = string.Empty;
            if (root.TryGetProperty("rootUrl", out var rootNode) && rootNode.ValueKind != JsonValueKind.Null)
            {
                if (rootNode.ValueKind != JsonValueKind.String)
                {
                    reason = "更新清单的 rootUrl 不是字符串";
                    return false;
                }

                rootUrl = (rootNode.GetString() ?? string.Empty).Trim();
                if (rootUrl.Length > MaxRootUrlLength)
                {
                    reason = "更新清单的 rootUrl 太长";
                    return false;
                }
            }

            if (!root.TryGetProperty("files", out var filesNode))
            {
                reason = "更新清单缺少文件列表";
                return false;
            }

            if (filesNode.ValueKind != JsonValueKind.Array)
            {
                reason = "更新清单的文件列表不是数组";
                return false;
            }

            if (filesNode.GetArrayLength() == 0)
            {
                reason = "更新清单里没有任何文件";
                return false;
            }

            if (filesNode.GetArrayLength() > MaxFiles)
            {
                reason = $"更新清单的文件太多（{filesNode.GetArrayLength()} 个）";
                return false;
            }

            var files = new List<UpdateFile>(filesNode.GetArrayLength());
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in filesNode.EnumerateArray())
            {
                if (!TryParseFile(item, out var file, out var fileReason))
                {
                    reason = fileReason;
                    return false;
                }

                if (!seen.Add(file.Path))
                {
                    reason = $"更新清单里的路径重复：{file.Path}";
                    return false;
                }

                files.Add(file);
            }

            manifest = new UpdateManifest(schema, version, rootUrl, files);
            reason = string.Empty;
            return true;
        }
    }

    /// <summary>
    /// 相对路径白名单：只能是「相对本软件目录」的普通路径。
    /// <c>..</c>、盘符、以分隔符开头、含非法字符一律拒绝——更新包绝不能写到程序目录外面去。
    /// </summary>
    public static bool IsSafeRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (path.Length > MaxPathLength) return false;
        if (path.StartsWith('/') || path.StartsWith('\\')) return false;
        if (path.Contains(':')) return false;
        if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;
        if (path.EndsWith('/') || path.EndsWith('\\')) return false;

        var segments = path.Split('/', '\\');
        foreach (var segment in segments)
        {
            if (segment.Length == 0) return false;
            if (segment == "." || segment == "..") return false;
            if (segment.Trim().Length != segment.Length) return false;
        }

        return true;
    }

    private static bool TryParseFile(JsonElement item, out UpdateFile file, out string reason)
    {
        file = new UpdateFile(string.Empty, 0, string.Empty);
        if (item.ValueKind != JsonValueKind.Object)
        {
            reason = "更新清单里有文件不是对象";
            return false;
        }

        if (!item.TryGetProperty("path", out var pathNode) || pathNode.ValueKind != JsonValueKind.String)
        {
            reason = "更新清单里有文件缺少路径";
            return false;
        }

        var path = (pathNode.GetString() ?? string.Empty).Replace('\\', '/').Trim();
        if (!IsSafeRelativePath(path))
        {
            reason = $"更新清单里的路径不安全：{(path.Length == 0 ? "空路径" : path)}";
            return false;
        }

        if (!item.TryGetProperty("size", out var sizeNode) || sizeNode.ValueKind != JsonValueKind.Number
            || !sizeNode.TryGetInt64(out var size) || size < 0)
        {
            reason = $"更新清单里 {path} 的文件大小不合法";
            return false;
        }

        if (!item.TryGetProperty("sha256", out var shaNode) || shaNode.ValueKind != JsonValueKind.String)
        {
            reason = $"更新清单里 {path} 的校验值不是 64 位十六进制";
            return false;
        }

        var sha = (shaNode.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        if (!IsSha256(sha))
        {
            reason = $"更新清单里 {path} 的校验值不是 64 位十六进制";
            return false;
        }

        file = new UpdateFile(path, size, sha);
        reason = string.Empty;
        return true;
    }

    /// <summary>64 位小写十六进制。</summary>
    public static bool IsSha256(string? text)
    {
        if (text is null || text.Length != 64) return false;
        foreach (var ch in text)
        {
            if (ch is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))) return false;
        }

        return true;
    }

    private static bool DeskString(JsonElement root, string name, int maxLength, out string value, out string reason)
    {
        value = string.Empty;
        reason = string.Empty;
        if (!root.TryGetProperty(name, out var node) || node.ValueKind == JsonValueKind.Null) return true;
        if (node.ValueKind != JsonValueKind.String)
        {
            reason = $"更新清单的 {name} 不是字符串";
            return false;
        }

        value = (node.GetString() ?? string.Empty).Trim();
        if (value.Length > maxLength)
        {
            reason = $"更新清单的 {name} 太长";
            return false;
        }

        return true;
    }
}
