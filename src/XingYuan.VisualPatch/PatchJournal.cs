using System.IO;
using System.Text.Json;

namespace XingYuan.VisualPatch;

/// <summary>
/// 补丁状态机可观察到的阶段名。<c>pending</c> 是“意图已落盘、还没动文件”的初始阶段；
/// 其余四个是里程碑，失败一律记 <c>Failed:&lt;具名原因&gt;</c>。
/// </summary>
public static class PatchStages
{
    /// <summary>意图已写入，尚未改动任何目标文件。</summary>
    public const string Pending = "pending";

    /// <summary>原件字节已存入 <c>_backup</c> 并复核过哈希。</summary>
    public const string BackedUp = "Backed-up";

    /// <summary>载荷已写入 <c>_staging</c> 并刷盘。</summary>
    public const string Staged = "Staged";

    /// <summary>已原子发布到目标，并复核过哈希。</summary>
    public const string Published = "Published";

    /// <summary>已按备份还原（或本来就无需覆盖）。</summary>
    public const string Restored = "Restored";

    /// <summary>失败阶段前缀。</summary>
    public const string FailedPrefix = "Failed:";

    /// <summary>拼出失败阶段名。</summary>
    public static string Failed(string reason) => FailedPrefix + reason;
}

/// <summary>一次补丁操作的意图与快照：崩在半路时，靠它知道“本来要做什么、原来是什么”。</summary>
public sealed record PatchIntent
{
    /// <summary>服区 id。</summary>
    public required string Region { get; init; }

    /// <summary>目标文件绝对路径。</summary>
    public required string TargetPath { get; init; }

    /// <summary>应用前目标是否已经存在。</summary>
    public required bool OriginalExisted { get; init; }

    /// <summary>应用前原件的 SHA-256；原来没有文件时为 <c>null</c>。</summary>
    public string? OriginalSha256 { get; init; }

    /// <summary>原件备份路径；原来没有文件时为 <c>null</c>。</summary>
    public string? BackupPath { get; init; }

    /// <summary>本次补丁载荷的 SHA-256。</summary>
    public required string PatchSha256 { get; init; }

    /// <summary>开始时间。</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>阶段，取值见 <see cref="PatchStages"/>。</summary>
    public required string Stage { get; init; }
}

/// <summary>回执：一条给人看、也能被断言读的落盘记录。</summary>
public sealed record PatchReceipt
{
    /// <summary>服区 id。</summary>
    public required string Region { get; init; }

    /// <summary>目标文件绝对路径。</summary>
    public required string TargetPath { get; init; }

    /// <summary>本次补丁载荷的 SHA-256。</summary>
    public required string PatchSha256 { get; init; }

    /// <summary>应用前原件的 SHA-256；原来没有文件时为 <c>null</c>。</summary>
    public string? OriginalSha256 { get; init; }

    /// <summary>阶段，取值见 <see cref="PatchStages"/>。</summary>
    public required string Stage { get; init; }

    /// <summary>是否成功。</summary>
    public required bool Ok { get; init; }

    /// <summary>写入时间。</summary>
    public required DateTimeOffset At { get; init; }
}

/// <summary>意图/回执的落盘结果。<see cref="Ok"/> 为 false 时 <see cref="Reason"/> 是具名原因。</summary>
public sealed record PatchJournalResult(bool Ok, PatchIntent? Intent, string? Reason)
{
    /// <summary>成功：带回读到的意图（写入时就是刚写进去的那份）。</summary>
    internal static PatchJournalResult Success(PatchIntent intent) => new(true, intent, null);

    /// <summary>失败：只带具名原因。</summary>
    internal static PatchJournalResult Fail(string reason) => new(false, null, reason);
}

/// <summary>
/// 意图与回执落盘：临时文件 + 刷盘 + 原子替换，读坏一律给具名原因而不是抛栈。
/// <para>
/// 原子替换是这里的全部意义：意图写到一半断电，下次启动看到半截 JSON 时会误判“没装过补丁”，
/// 于是把用户的原件当成垃圾覆盖掉。半截文件是不可能出现的，坏文件只能是别人改的。
/// </para>
/// </summary>
public static class PatchJournal
{
    /// <summary>读坏（不存在、半截、字段缺失、不是本工具的 JSON）。</summary>
    public const string Unreadable = "journal-unreadable";

    /// <summary>写不进去（目录不可写、磁盘满、被占用）。</summary>
    public const string Unwritable = "journal-unwritable";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>写意图：先落临时文件并 <c>Flush(true)</c>，再原子替换成正式文件。</summary>
    public static PatchJournalResult Write(string path, PatchIntent intent)
    {
        ArgumentNullException.ThrowIfNull(intent);
        if (string.IsNullOrWhiteSpace(path)) return PatchJournalResult.Fail(Unwritable);

        var temp = path + ".tmp";
        try
        {
            var folder = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

            var bytes = JsonSerializer.SerializeToUtf8Bytes(intent, Json);
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(path))
            {
                File.Replace(temp, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, path);
            }

            return PatchJournalResult.Success(intent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or JsonException)
        {
            TryDelete(temp);
            return PatchJournalResult.Fail(Unwritable);
        }
    }

    /// <summary>读意图：文件不存在也算读坏（调用方据此拒绝恢复，fail-closed）。</summary>
    public static PatchJournalResult TryRead(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return PatchJournalResult.Fail(Unreadable);

        try
        {
            var bytes = File.ReadAllBytes(path);
            var intent = JsonSerializer.Deserialize<PatchIntent>(bytes, Json);
            if (intent is null
                || string.IsNullOrWhiteSpace(intent.Region)
                || string.IsNullOrWhiteSpace(intent.TargetPath)
                || string.IsNullOrWhiteSpace(intent.Stage))
            {
                return PatchJournalResult.Fail(Unreadable);
            }

            return PatchJournalResult.Success(intent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or JsonException)
        {
            return PatchJournalResult.Fail(Unreadable);
        }
    }

    /// <summary>写回执：与意图同样原子落盘；失败只返回 false，不影响状态机结论。</summary>
    public static bool WriteReceipt(string path, PatchReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (string.IsNullOrWhiteSpace(path)) return false;

        var temp = path + ".tmp";
        try
        {
            var folder = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

            var bytes = JsonSerializer.SerializeToUtf8Bytes(receipt, Json);
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(path))
            {
                File.Replace(temp, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, path);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or JsonException)
        {
            TryDelete(temp);
            return false;
        }
    }

    /// <summary>删临时文件；删不掉也无所谓（它是 <c>.tmp</c>，不参与任何判定）。</summary>
    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
    }
}
