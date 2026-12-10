using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using XingYuan.Core.Logging;

namespace XingYuan.Core.Storage;

/// <summary>
/// 库体量治理（1-11）：启动时按 <see cref="RunRetention"/> 删掉窗口外的运行与超量事件。
///
/// 两条硬约束决定了下面的写法：
/// 1. **不能拖慢握手**——维护和 App 的 10 秒握手在同一条启动路径上，所以每批之间回看预算，
///    超了就停、下次启动接着删；候选每次重算，不引入游标（游标一旦写错就是「永远删不到」）。
/// 2. **失败不能连带台账不可用**——整段吞异常只 WARN。<c>Open</c> 已经把库损坏挡在外面，
///    这里能出的错基本是锁/IO，重试一次通常就好，非要把启动也一起拖垮。
/// </summary>
public sealed partial class SqliteRunStore
{
    /// <summary>每批删多少个运行。批越小预算回跳越勤，但事务次数越多；200 是实测折中。</summary>
    private const int VictimBatch = 200;

    /// <summary>事件行数裁剪每批的条数：一条 DELETE 带子查询，别让单事务太长。</summary>
    private const int EventBatch = 20_000;

    /// <summary>
    /// 跑一次治理。返回实际删了多少；<c>Skipped</c>/<c>Partial</c>/<c>Note</c> 三种「没删完」的原因要分开，
    /// 否则下次排查只会看到「为什么历史还在」。
    /// </summary>
    public StoreMaintenance Maintain(RunRetention? policy = null)
    {
        var keep = policy ?? RunRetention.Default;
        lock (_gate)
        {
            if (_disposed) return StoreMaintenance.Nothing with { Note = "disposed" };
            if (keep.BudgetMs <= 0) return StoreMaintenance.Nothing with { Skipped = true };

            var watch = Stopwatch.StartNew();
            var runs = 0;
            var steps = 0;
            var events = 0;
            var partial = false;
            string? note = null;

            try
            {
                ExecIn(_db, null, "CREATE TEMP TABLE IF NOT EXISTS victim(run_id TEXT PRIMARY KEY);");
                ExecIn(_db, null, "DELETE FROM victim;");

                runs = PruneRuns(keep, watch, ref events, ref steps, ref partial);
                events += PruneEvents(keep, watch, ref partial);
            }
            catch (Exception ex) when (ex is SqliteException or InvalidCastException or FormatException or OverflowException)
            {
                // 已经提交的批次不会回滚：删到哪算哪，下次启动重算候选即可（幂等）。
                note = $"maintain-failed:{ex.GetType().Name}";
                _log?.Warn($"run store: 清理历史失败（{note}: {ex.Message}），台账照常使用，下次启动再试");
            }
            finally
            {
                try { ExecIn(_db, null, "DROP TABLE IF EXISTS victim;"); } catch (SqliteException) { /* 临时表，掉不掉都无所谓 */ }
            }

            watch.Stop();
            if (runs > 0 || steps > 0 || events > 0)
            {
                // 删掉的页留在 WAL 里没意义：顺手截断，别让下一次开库多扫一遍。
                try { ExecIn(_db, null, "PRAGMA wal_checkpoint(TRUNCATE);"); }
                catch (SqliteException ex) { note ??= $"checkpoint-skipped:{ex.SqliteErrorCode}"; }
            }

            var report = new StoreMaintenance(runs, steps, events, watch.ElapsedMilliseconds, false, partial, note);

            // 体量看得见：删完的页进自由列表（free），不立刻变小，但会被后续写入复用——这就是「封顶」。
            var line = $"{report.Describe()} pages={ScalarLong(_db, "PRAGMA page_count;")} " +
                $"free={ScalarLong(_db, "PRAGMA freelist_count;")}";
            if (note is not null) _log?.Warn(line); else _log?.Info(line);
            return report;
        }
    }

    /// <summary>
    /// 按运行级联：删一批窗口外的已收尾运行，连带它们的 steps / events。
    /// 候选走 <c>runs_started</c> 索引，<c>OFFSET keep</c> 跳过要保留的最新那批——
    /// 删除只从旧的一头发生，所以 offset 在批次之间不用重算。
    /// </summary>
    private int PruneRuns(RunRetention keep, Stopwatch watch, ref int events, ref int steps, ref bool partial)
    {
        var cutoff = Format(DateTimeOffset.Now.AddDays(-Math.Max(keep.KeepDays, 0)));
        var offset = Math.Max(keep.KeepRuns, 0);
        var deleted = 0;

        while (true)
        {
            using var tx = _db.BeginTransaction();
            ExecIn(_db, tx, "DELETE FROM victim;");
            var picked = ExecIn(
                _db,
                tx,
                """
                INSERT OR IGNORE INTO victim(run_id)
                SELECT run_id FROM runs
                WHERE has_end = 1 AND started_at < $cutoff
                ORDER BY started_at DESC LIMIT $batch OFFSET $keep;
                """,
                ("$cutoff", cutoff), ("$batch", VictimBatch), ("$keep", offset));
            if (picked == 0)
            {
                tx.Commit();
                break;
            }

            // 确认真有下一批才看预算：删干净的最后一轮报「预算用完，下次继续」会让人以为历史还在盘上。
            if (watch.ElapsedMilliseconds >= keep.BudgetMs)
            {
                partial = true;
                break; // 未提交的事务随 dispose 回滚，victims 一并作废，下次重算
            }

            // 三张表同事务删：中途断电也不会留下「runs 没了、steps 还在」的孤儿。
            events += ExecIn(_db, tx, "DELETE FROM events WHERE run_id IN (SELECT run_id FROM victim);");
            steps += ExecIn(_db, tx, "DELETE FROM steps WHERE run_id IN (SELECT run_id FROM victim);");
            deleted += ExecIn(_db, tx, "DELETE FROM runs WHERE run_id IN (SELECT run_id FROM victim);");
            tx.Commit();
        }

        return deleted;
    }

    /// <summary>
    /// 按行数封顶：<c>events</c> 超过上限时删最旧的一批，但只删已收尾运行的事件——
    /// 正在跑（或中断待续）的那次运行，时间线必须是完整的，否则「出了什么事」就查不动了。
    /// </summary>
    private int PruneEvents(RunRetention keep, Stopwatch watch, ref bool partial)
    {
        if (keep.MaxEvents <= 0) return 0;

        var maxId = ScalarLong(_db, "SELECT IFNULL(max(id),0) FROM events;");
        // 至少留 EventKeepMin 条：下限比上限更硬，配置写反了也不至于把时间线清空。
        var cutoffId = Math.Min(maxId - keep.MaxEvents, maxId - Math.Max(keep.EventKeepMin, 1));
        var deleted = 0;

        while (cutoffId > 0)
        {
            // 先确认「还有可删的」再看预算：删干净的最后一轮不能报「预算用完」，那会让人以为历史还在盘上。
            var pending = ScalarLong(
                _db,
                """
                SELECT count(*) FROM (
                    SELECT id FROM events
                    WHERE id <= $cut AND run_id IN (SELECT run_id FROM runs WHERE has_end = 1)
                    LIMIT $batch);
                """,
                ("$cut", cutoffId), ("$batch", EventBatch));
            if (pending == 0) break;
            if (watch.ElapsedMilliseconds >= keep.BudgetMs)
            {
                partial = true;
                break;
            }

            using var tx = _db.BeginTransaction();
            deleted += ExecIn(
                _db,
                tx,
                """
                DELETE FROM events WHERE id IN (
                    SELECT id FROM events
                    WHERE id <= $cut AND run_id IN (SELECT run_id FROM runs WHERE has_end = 1)
                    LIMIT $batch);
                """,
                ("$cut", cutoffId), ("$batch", EventBatch));
            tx.Commit();
        }

        return deleted;
    }

    private static int ExecIn(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = Command(db, tx, sql, args);
        return cmd.ExecuteNonQuery();
    }

    private static long ScalarLong(SqliteConnection db, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = Command(db, null, sql, args);
        return long.TryParse(cmd.ExecuteScalar()?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : 0;
    }
}
