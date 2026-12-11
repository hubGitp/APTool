using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using XingYuan.Core.Logging;

namespace XingYuan.Core.Storage;

/// <summary>业务库文件级的杂项：哈希、旁挂文件清理。迁移与门禁用同一套，避免「两个地方各算一种哈希」。</summary>
public static class BusinessStoreHashing
{
    /// <summary>
    /// 文件 SHA-256（小写十六进制）。用于「源库没被改动」这类断言。
    /// <para>
    /// 共享模式必须放宽：真实场景里源库往往正被 Worker 的连接开着（写句柄），
    /// <c>File.OpenRead</c> 的 <see cref="FileShare.Read"/> 会直接撞成共享冲突（ERROR_SHARING_VIOLATION）。
    /// </para>
    /// </summary>
    public static string Sha256(string path)
    {
        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
            FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}

/// <summary>业务库的旁挂文件（WAL / SHM / 回滚日志）清理。</summary>
public static class BusinessStoreFiles
{
    /// <summary>
    /// 删掉库旁边的 <c>-wal</c> / <c>-shm</c> / <c>-journal</c>。
    /// 只在「库已经关闭、即将 File.Replace / 覆盖」时调用：留着旧库的 WAL 去配新库的主文件＝把好库读成坏库。
    /// </summary>
    public static void DeleteSidecars(string databasePath, AgentLog? log = null)
    {
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            var path = databasePath + suffix;
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log?.Warn($"business store: 旁挂文件清理失败（{path}）：{ex.Message}");
            }
        }
    }
}

/// <summary>
/// 冻结标记：<c>&lt;kind&gt;.db.frozen.json</c>。
/// <para>
/// 一旦落盘，这个库对写操作永久只读，直到人工解除（<see cref="Delete"/>）。这是「宁可停写也不带病跑」的落地点：
/// 迁移把库换成了坏的样子、或目标库已经有过业务提交，都必须停在这里而不是继续覆盖。
/// </para>
/// 标记文件存在但读不出来时按 <c>marker-unreadable</c> 处理——**不能**当成「没有标记」，否则坏文件会被当成健康库写穿。
/// </summary>
public sealed record BusinessStoreFrozen(string Reason, DateTimeOffset FrozenAt, string Database, string? Backup)
{
    public const string Suffix = ".frozen.json";

    /// <summary>标记文件的序列化口径：驼峰属性名，与 <see cref="Read"/> 读的键一一对应（默认 PascalCase 会读不回来）。</summary>
    private static readonly JsonSerializerOptions Format = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>冻结原因在状态里的呈现形式（<c>business-frozen:&lt;原因&gt;</c>）。</summary>
    public string Degraded => "business-frozen:" + Reason;

    public static string PathFor(string databasePath) => databasePath + Suffix;

    /// <summary>读标记；没有返回 <c>null</c>，有但读不出来返回 <c>marker-unreadable</c> 记录。</summary>
    public static BusinessStoreFrozen? Read(string databasePath)
    {
        var path = PathFor(databasePath);
        if (!File.Exists(path)) return null;
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            var reason = node?["reason"]?.GetValue<string>();
            var atText = node?["frozenAt"]?.GetValue<string>();
            var at = DateTimeOffset.TryParse(atText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : DateTimeOffset.MinValue;
            return new BusinessStoreFrozen(
                string.IsNullOrWhiteSpace(reason) ? "marker-unreadable" : reason,
                at,
                node?["database"]?.GetValue<string>() ?? databasePath,
                node?["backup"]?.GetValue<string>());
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
                                      or InvalidOperationException or FormatException)
        {
            return new BusinessStoreFrozen("marker-unreadable", DateTimeOffset.MinValue, databasePath, null);
        }
    }

    /// <summary>写标记（原子替换：先写临时文件再 Move，避免半个 JSON 被当成可读标记）。</summary>
    public static void Write(string databasePath, string reason, string? backup = null, AgentLog? log = null)
    {
        var record = new BusinessStoreFrozen(reason, DateTimeOffset.Now, databasePath, backup);
        var path = PathFor(databasePath);
        var temp = path + ".tmp";
        var json = JsonSerializer.Serialize(record, Format);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(temp, json);
        File.Move(temp, path, overwrite: true);
        log?.Warn($"business store: 已冻结 {databasePath}（{reason}），解除前不会写入");
    }

    /// <summary>解除冻结（人工确认库已修好后调用）。</summary>
    public static bool Delete(string databasePath)
    {
        var path = PathFor(databasePath);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }
}
