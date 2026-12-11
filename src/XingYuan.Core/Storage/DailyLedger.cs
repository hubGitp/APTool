using System.Text;
using System.Text.Json;

namespace XingYuan.Core.Storage;

/// <summary>
/// 台账阶段。<see cref="Intent"/> 在点击之前落盘，<see cref="Done"/> 在确认之后补记。
/// 只有 Intent 的项也按「已领」算：宁可少领一次，也不重复领取。
/// </summary>
public enum DailyPhase
{
    Intent,
    Done,
}

/// <summary>一条台账记录。<see cref="Date"/> 是本地日期键（已按重置点偏移），<see cref="AtTicks"/> 是 UTC ticks。</summary>
public sealed record DailyEntry(string Date, string Section, string Item, DailyPhase Phase, long AtTicks);

/// <summary>
/// 整份台账的读取结论。<see cref="TailTorn"/> 表示末行被崩溃撕断（可修复，只丢半行），
/// <see cref="Problem"/> 非空表示中段损坏（不可修复，调用方必须 fail-closed）。
/// </summary>
public sealed record DailyLedgerLoad(IReadOnlyList<DailyEntry> Entries, bool TailTorn, string? Problem);

/// <summary>
/// 每日领取台账：一行一条 JSON 的追加文件。
///
/// <para>
/// 为什么不复用运行台账（<see cref="IRunStore"/>）：那份按 runId 组织，查不出「今天这一项领过没有」，
/// 往 meta 里塞会污染既有口径；而 JSONL 回退实现没有 meta。这里只关心「某项某天是否已点」，
/// 独立小文件最省事，也便于人眼看懂。
/// </para>
///
/// <para>
/// 写入一律 <c>Flush(true)</c>：意图必须在点击之前真正落到盘上，否则崩溃后重启会重领。
/// </para>
/// </summary>
public sealed class DailyLedger
{
    public const string FileName = "daily-ledger.jsonl";

    private readonly string _filePath;

    public DailyLedger(string filePath) => _filePath = filePath;

    public string FilePath => _filePath;

    /// <summary>默认落盘位置：Worker 数据目录；没给数据目录时回落到程序目录（与运行台账同口径）。</summary>
    public static string ResolvePath(string? dataDirectory)
    {
        var root = string.IsNullOrWhiteSpace(dataDirectory) ? AppContext.BaseDirectory : dataDirectory!;
        return Path.Combine(root, FileName);
    }

    /// <summary>读全部记录。文件不存在等于「今天什么都没领」。</summary>
    public DailyLedgerLoad Load()
    {
        if (!File.Exists(_filePath)) return new DailyLedgerLoad([], false, null);

        var entries = new List<DailyEntry>();
        var lines = File.ReadAllLines(_filePath);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) continue;
            if (TryParse(line, out var entry))
            {
                entries.Add(entry);
                continue;
            }

            // 末行不完整 = 崩溃撕断（半行）；落在中间 = 文件被改坏。
            return IsLastContentLine(lines, i)
                ? new DailyLedgerLoad(entries, true, null)
                : new DailyLedgerLoad(entries, false, $"line-{i + 1}");
        }

        return new DailyLedgerLoad(entries, false, null);
    }

    /// <summary>
    /// 把末行半条撕断的记录剪掉（先写临时文件再替换）。不修就会永久挡住当天的领取：
    /// 每天读都判撕断，于是每天都不写，撕断的尾巴永远在。
    /// </summary>
    public void RepairTornTail()
    {
        if (!File.Exists(_filePath)) return;

        var lines = File.ReadAllLines(_filePath);
        var keep = new List<string>(lines.Length);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) continue;
            if (TryParse(line, out _))
            {
                keep.Add(line);
                continue;
            }

            if (IsLastContentLine(lines, i)) break;
            keep.Add(line);
        }

        var builder = new StringBuilder();
        foreach (var line in keep)
        {
            builder.Append(line).Append('\n');
        }

        var temp = _filePath + ".repair";
        File.WriteAllText(temp, builder.ToString(), new UTF8Encoding(false));
        File.Move(temp, _filePath, overwrite: true);
    }

    /// <summary>台账目录不存在就建。写权限探测与 <see cref="Append"/> 共用一条口径，免得「探测说写不进、其实能写」。</summary>
    public void EnsureDirectory()
    {
        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
    }

    /// <summary>追加一条记录并落盘。写失败会让调用方 fail-closed（点不下去，总比错点强）。</summary>
    public void Append(DailyEntry entry)
    {
        EnsureDirectory();

        var line = Serialize(entry) + "\n";
        var bytes = Encoding.UTF8.GetBytes(line);
        using var stream = new FileStream(_filePath, FileMode.Append, FileAccess.Write, FileShare.Read);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    private static bool IsLastContentLine(string[] lines, int index)
    {
        for (var i = index + 1; i < lines.Length; i++)
        {
            if (lines[i].Trim().Length != 0) return false;
        }

        return true;
    }

    private static string Serialize(DailyEntry entry) =>
        JsonSerializer.Serialize(new DailyEntryDto(
            entry.Date,
            entry.Section,
            entry.Item,
            entry.Phase == DailyPhase.Intent ? "intent" : "done",
            entry.AtTicks));

    private static bool TryParse(string line, out DailyEntry entry)
    {
        entry = null!;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!TryString(root, "date", out var date)) return false;
            if (!TryString(root, "section", out var section)) return false;
            if (!TryString(root, "item", out var item)) return false;
            if (!TryString(root, "phase", out var phaseText)) return false;
            if (!root.TryGetProperty("at", out var atElement) || !atElement.TryGetInt64(out var at)) return false;

            DailyPhase? phase = phaseText switch
            {
                "intent" => DailyPhase.Intent,
                "done" => DailyPhase.Done,
                _ => null,
            };
            if (phase is null) return false;

            entry = new DailyEntry(date, section, item, phase.Value, at);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String) return false;
        var text = element.GetString();
        if (string.IsNullOrEmpty(text)) return false;
        value = text;
        return true;
    }

    private sealed record DailyEntryDto(string date, string section, string item, string phase, long at);
}
