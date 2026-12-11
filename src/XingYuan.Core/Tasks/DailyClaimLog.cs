using XingYuan.Core.Storage;
using XingYuan.Core.Vision;

namespace XingYuan.Core.Tasks;

/// <summary>
/// 「这一天这一块点过没有」的唯一入口。<see cref="DailyRunner"/> 只认这个接口，
/// 因此「先写台账再点击」的顺序被钉在状态机里，而不是散在各个调用点。
/// </summary>
public interface IDailyClaimLog
{
    /// <summary>今天（含跨重置点护栏）是否已经领取过这一块。</summary>
    bool IsClaimed(string section);

    /// <summary>点击之前必须调用。写不下去要抛 <see cref="DailyDataException"/>，调用方据此拒绝点击。</summary>
    void MarkIntent(string section);

    /// <summary>看到确认之后补记。失败只记警告，不推翻已经发生的领取。</summary>
    void MarkDone(string section);
}

/// <summary>
/// 台账支撑的去重记录。读取只做一次并缓存结论：一轮任务里不会重复解析同一个文件，
/// 也不会因为「读到一半文件变了」得出前后矛盾的结论。
/// </summary>
public sealed class DailyClaimLog : IDailyClaimLog
{
    private readonly DailyLedger _ledger;
    private readonly string _dateKey;
    private readonly Func<long> _nowTicks;
    private readonly int _guardHours;
    private readonly Action<string>? _warn;
    private readonly HashSet<string> _claimed = new(StringComparer.Ordinal);
    private bool _loaded;

    public DailyClaimLog(
        DailyLedger ledger,
        string dateKey,
        Func<long> nowTicks,
        int guardHours,
        Action<string>? warn = null)
    {
        _ledger = ledger;
        _dateKey = dateKey;
        _nowTicks = nowTicks;
        _guardHours = guardHours;
        _warn = warn;
    }

    public string DateKey => _dateKey;

    public string FilePath => _ledger.FilePath;

    public bool IsClaimed(string section)
    {
        Ensure();
        return _claimed.Contains(section);
    }

    public void MarkIntent(string section) => Write(section, DailyPhase.Intent);

    public void MarkDone(string section)
    {
        try
        {
            Write(section, DailyPhase.Done);
        }
        catch (DailyDataException ex)
        {
            // 已经点下去了：补记失败不能反过来判这次领取失败，只留警告（下一次仍按已领处理）。
            _warn?.Invoke($"daily 补记完成失败：{ex.Reason}");
        }
    }

    private void Write(string section, DailyPhase phase)
    {
        Ensure();
        try
        {
            _ledger.Append(new DailyEntry(_dateKey, section, DailySections.ItemOf(section), phase, _nowTicks()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DailyDataException($"daily-ledger-unwritable:{ex.Message}");
        }

        if (phase == DailyPhase.Intent) _claimed.Add(section);
    }

    private void Ensure()
    {
        if (_loaded) return;

        DailyLedgerLoad load;
        try
        {
            load = _ledger.Load();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DailyDataException($"daily-ledger-unreadable:{ex.Message}");
        }

        if (load.Problem is { } problem) throw new DailyDataException($"daily-ledger-unreadable:{problem}");

        if (load.TailTorn)
        {
            // 末日半行是崩溃撕断的，剪掉才能继续追加。那一笔按「没领过」处理，所以必须留警告：
            // 万一半行正是崩溃前的领取意图，今天就会多领一次——这是唯一胜过硬锁死一整天的取舍。
            try
            {
                _ledger.RepairTornTail();
                _warn?.Invoke("daily 台账末行被崩溃撕断，已剪掉半行（该条按未领处理）");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new DailyDataException($"daily-ledger-unwritable:{ex.Message}");
            }
        }

        // 写权限在这里先探一次：等第一次 MarkIntent 才发现写不进，登录段的点击早就发出去了，
        // 「台账写不进就一次都不点」就成了空话。
        try
        {
            // Append 会先建目录，探测也得先建：否则「数据目录还没建」会被误判成没写权限、整轮拒绝开工。
            _ledger.EnsureDirectory();
            using var probe = new FileStream(_ledger.FilePath, FileMode.Append, FileAccess.Write, FileShare.Read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DailyDataException($"daily-ledger-unwritable:{ex.Message}");
        }

        foreach (var section in DailySections.All)
        {
            var claimed = DailyLedgerQuery.IsClaimed(
                load.Entries, section, DailySections.ItemOf(section), _dateKey, _nowTicks(), _guardHours);
            if (claimed) _claimed.Add(section);
        }

        _loaded = true;
    }
}
