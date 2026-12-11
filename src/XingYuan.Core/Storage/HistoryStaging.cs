using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using XingYuan.Core.Gacha;
using XingYuan.Core.Hosting;
using XingYuan.Core.Logging;

namespace XingYuan.Core.Storage;

// 3-4「2B 分块暂存提交」的落盘与核对：一档案一写入会话、块 ≤512 KiB、总量 ≤64 MiB、保留 10 分钟。
//
// 暂存不进数据库：它是「还没被确认的事实」，放进业务库就等于把未核对的数据变成了记录。
// 每个批次一个目录（<档案根>/history/stage/<batchId>/<序号>.chunk），提交成功或终局拒绝后整目录删掉，
// Worker 重启后由 RecoverOrphans 按 mtime 回收——进程崩在提交中途不会留下半条记录。

/// <summary>
/// 暂存令牌：绑定档案、服区、连接代次、声明的条数与整批摘要。
/// 任何一项对不上都不发布——档案在预览后被切换是最容易被忽略的那种错。
/// </summary>
/// <param name="Scope">档案 + 服区。</param>
/// <param name="Generation">连接/会话代次（App 每次重连自增）。</param>
/// <param name="ExpectedCount">整批记录条数。</param>
/// <param name="ExpectedDigest">整批载荷的 SHA-256（见 <see cref="HistoryStaging.DigestOf"/>）。</param>
/// <param name="SourceNamespace">来源命名空间（决定用哪个解析器）。</param>
public sealed record HistoryStageDeclaration(
    AccountScope Scope, long Generation, int ExpectedCount, string ExpectedDigest, string SourceNamespace);

/// <summary>一块暂存的结论。<see cref="Reason"/> 只在失败时非空。</summary>
public sealed record HistoryStageResult(bool Ok, int ReceivedChunks, long StagedBytes, string? Reason)
{
    /// <summary>失败。</summary>
    public static HistoryStageResult Fail(string reason) => new(false, 0, 0, reason);
}

/// <summary>
/// 分块暂存会话。线程安全（一把锁），不碰管道、不碰命令分发：Worker 只负责把 IPC 载荷递进来。
///
/// <para>
/// 具名原因：<c>history-stage-timeout</c>（超过保留期）/ <c>history-stage-too-large</c>（块或总量超限）/
/// <c>history-stage-session-closed</c>（没有会话、或换了批次）/ <c>history-stage-index-gap</c>（块序号跳号）/
/// <c>history-stage-index-duplicate</c> / <c>history-stage-scope-mismatch</c>（档案、服区或代次不一致）/
/// <c>history-stage-io-failed</c> / <c>history-commit-digest-mismatch</c> / <c>history-commit-count-mismatch</c> /
/// <c>history-commit-need-review</c>（有行没通过解析）/ <c>history-commit-parse-failed:&lt;原因&gt;</c>。
/// </para>
/// </summary>
public sealed class HistoryStaging
{
    /// <summary>单块上限 512 KiB（小于协议 4 MiB 帧上限，留出 JSON 包装的余量）。</summary>
    public const int MaxChunkBytes = 512 * 1024;

    /// <summary>一次导入的暂存总量上限 64 MiB。</summary>
    public const long MaxTotalBytes = 64L * 1024 * 1024;

    /// <summary>未提交暂存的保留期：10 分钟。</summary>
    public static readonly TimeSpan DefaultRetention = TimeSpan.FromMinutes(10);

    private static readonly UTF8Encoding NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly object _gate = new();
    private readonly AccountScope _scope;
    private readonly AgentLog? _log;
    private readonly string _stageDirectory;
    private readonly TimeSpan _retention;
    private readonly Func<DateTimeOffset> _clock;
    private Session? _session;

    /// <param name="scope">档案 + 服区（暂存目录与提交目标都由它决定）。</param>
    /// <param name="stageRoot">暂存根目录；默认 <c>&lt;档案根&gt;/history/stage</c>。</param>
    /// <param name="retention">保留期；默认 10 分钟。</param>
    /// <param name="clock">时间源（测试注入假时钟，正常留 <c>null</c>）。</param>
    /// <param name="log">日志。</param>
    public HistoryStaging(
        AccountScope scope,
        string? stageRoot = null,
        TimeSpan? retention = null,
        Func<DateTimeOffset>? clock = null,
        AgentLog? log = null)
    {
        _scope = scope;
        _log = log;
        _retention = retention ?? DefaultRetention;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _stageDirectory = stageRoot ?? DefaultStageDirectory(scope);
    }

    /// <summary>暂存根目录（诊断包要带上它，看有没有残留）。</summary>
    public string StageDirectory => _stageDirectory;

    /// <summary>当前打开的批次；没有会话时为 <c>null</c>。</summary>
    public string? OpenBatchId
    {
        get
        {
            lock (_gate)
            {
                return _session?.BatchId;
            }
        }
    }

    /// <summary>默认暂存根：<c>&lt;档案根&gt;/history/stage</c>（每档案一份，切档案就换目录）。</summary>
    public static string DefaultStageDirectory(AccountScope scope)
        => Path.Combine(AccountPaths.Root(scope), "history", "stage");

    /// <summary>整批载荷的摘要：UTF-8 字节的 SHA-256，小写十六进制。App 与 Worker 必须用同一份算法。</summary>
    public static string DigestOf(string payload)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload ?? string.Empty))).ToLowerInvariant();

    /// <summary>
    /// 收一块。第一块必须带 <paramref name="declaration"/>（会话令牌）；后续块可以省略但要与首块一致。
    /// </summary>
    public HistoryStageResult Stage(string batchId, int chunkIndex, string payload, HistoryStageDeclaration? declaration = null)
    {
        if (!IsValidBatchId(batchId)) return HistoryStageResult.Fail("history-batch-invalid");
        if (chunkIndex < 0) return HistoryStageResult.Fail("history-stage-index-gap");
        if (payload is null) return HistoryStageResult.Fail("history-stage-empty");

        var bytes = Encoding.UTF8.GetByteCount(payload);
        if (bytes > MaxChunkBytes)
        {
            _log?.Warn($"history staging: 块 {chunkIndex} 有 {bytes} 字节，超过 {MaxChunkBytes} 上限，拒绝");
            return HistoryStageResult.Fail("history-stage-too-large");
        }

        lock (_gate)
        {
            var now = _clock();
            if (_session is { } stale && IsExpired(stale, now))
            {
                DropSessionLocked();
                return HistoryStageResult.Fail("history-stage-timeout");
            }

            if (_session is null)
            {
                if (declaration is null) return HistoryStageResult.Fail("history-stage-session-closed");
                if (!AccountPaths.IsSameScope(declaration.Scope, _scope)) return HistoryStageResult.Fail("history-stage-scope-mismatch");
                if (declaration.ExpectedCount <= 0 || string.IsNullOrWhiteSpace(declaration.ExpectedDigest))
                {
                    return HistoryStageResult.Fail("history-commit-declaration-invalid");
                }

                try
                {
                    // 同批次目录如果还在（上次崩在中途），整目录重来：新会话的证据不该和旧块混在一起。
                    ResetDirectoryLocked(batchId);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log?.Warn($"history staging: 清理旧暂存失败（{batchId}）：{ex.Message}");
                    return HistoryStageResult.Fail("history-stage-io-failed");
                }

                _session = new Session(batchId, declaration, now);
                _log?.Info($"history staging: 打开写入会话（批次 {batchId}，声明 {declaration.ExpectedCount} 条）");
            }

            var session = _session!;
            if (!string.Equals(session.BatchId, batchId, StringComparison.Ordinal))
            {
                return HistoryStageResult.Fail("history-stage-session-closed");
            }

            if (declaration is not null && !SameDeclaration(session.Declaration, declaration))
            {
                return HistoryStageResult.Fail("history-stage-scope-mismatch");
            }

            if (chunkIndex < session.NextIndex) return HistoryStageResult.Fail("history-stage-index-duplicate");
            if (chunkIndex > session.NextIndex) return HistoryStageResult.Fail("history-stage-index-gap");
            if (session.Bytes + bytes > MaxTotalBytes)
            {
                _log?.Warn($"history staging: 批次 {batchId} 暂存已达 {session.Bytes} 字节，超出总量上限，拒绝");
                return HistoryStageResult.Fail("history-stage-too-large");
            }

            try
            {
                Directory.CreateDirectory(BatchDirectory(batchId));
                File.WriteAllText(ChunkPath(batchId, chunkIndex), payload, NoBom);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log?.Warn($"history staging: 写暂存块失败（{batchId} #{chunkIndex}）：{ex.Message}");
                return HistoryStageResult.Fail("history-stage-io-failed");
            }

            session.NextIndex++;
            session.Bytes += bytes;
            session.TouchedAt = _clock();
            return new HistoryStageResult(true, session.NextIndex, session.Bytes, null);
        }
    }

    /// <summary>
    /// 末块核对并发布：拼载荷 → 核对摘要 → 解析 → 核对条数 → 交给 <paramref name="publish"/> 单事务写入。
    /// 无论发布成功、幂等命中还是终局拒绝，暂存都会清掉（暂存不是存档）。
    /// </summary>
    public HistoryCommitOutcome Commit(Func<HistoryStagedBatch, HistoryCommitOutcome> publish, string? batchId = null)
    {
        ArgumentNullException.ThrowIfNull(publish);
        lock (_gate)
        {
            if (_session is not { } session) return HistoryCommitOutcome.Reject("history-stage-session-closed");
            if (batchId is not null && !string.Equals(session.BatchId, batchId, StringComparison.Ordinal))
            {
                return HistoryCommitOutcome.Reject("history-stage-session-closed");
            }

            if (IsExpired(session, _clock()))
            {
                DropSessionLocked();
                return HistoryCommitOutcome.Reject("history-stage-timeout");
            }

            string payload;
            try
            {
                payload = ReadChunksLocked(session);
            }
            catch (FileNotFoundException)
            {
                DropSessionLocked();
                return HistoryCommitOutcome.Reject("history-stage-index-gap");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log?.Warn($"history staging: 读暂存失败（{session.BatchId}）：{ex.Message}");
                DropSessionLocked();
                return HistoryCommitOutcome.Reject("history-stage-io-failed");
            }

            var digest = DigestOf(payload);
            if (!string.Equals(digest, session.Declaration.ExpectedDigest, StringComparison.OrdinalIgnoreCase))
            {
                _log?.Warn($"history staging: 批次 {session.BatchId} 摘要不符（声明 {session.Declaration.ExpectedDigest}，实收 {digest}）");
                DropSessionLocked();
                return HistoryCommitOutcome.Reject("history-commit-digest-mismatch");
            }

            var parsed = Parse(payload, session.Declaration.SourceNamespace);
            if (parsed.FatalReason is { } fatal)
            {
                DropSessionLocked();
                return HistoryCommitOutcome.Reject("history-commit-parse-failed:" + fatal);
            }

            if (parsed.Rejected > 0)
            {
                // 有行没通过解析＝还没人工核对完，整批不发布（半批入库会让统计分母失真）。
                _log?.Warn($"history staging: 批次 {session.BatchId} 有 {parsed.Rejected} 行未通过解析，转人工核对");
                DropSessionLocked();
                return HistoryCommitOutcome.Reject("history-commit-need-review");
            }

            var records = new List<GachaRecord>(parsed.Items.Count);
            foreach (var item in parsed.Items)
            {
                if (item.Record is { } record) records.Add(record);
            }

            if (records.Count != session.Declaration.ExpectedCount)
            {
                _log?.Warn($"history staging: 批次 {session.BatchId} 声明 {session.Declaration.ExpectedCount} 条，实收 {records.Count} 条");
                DropSessionLocked();
                return HistoryCommitOutcome.Reject("history-commit-count-mismatch");
            }

            var batch = new HistoryStagedBatch(session.BatchId, session.Declaration.SourceNamespace, digest, records.Count, records);
            var outcome = publish(batch);
            DropSessionLocked();
            _log?.Info($"history staging: 批次 {session.BatchId} 发布 {outcome.Status}（写入 {outcome.Written} 条，跳过 {outcome.Skipped} 条）");
            return outcome;
        }
    }

    /// <summary>丢弃当前会话（断连、切档案、换服区、用户取消都走这里）。返回清掉的暂存目录数。</summary>
    public int Abort(string? reason = null)
    {
        lock (_gate)
        {
            if (_session is not { } session) return 0;
            DropSessionLocked();
            _log?.Info($"history staging: 丢弃批次 {session.BatchId} 的暂存（{reason ?? "history-stage-session-closed"}）");
            return 1;
        }
    }

    /// <summary>周期清理：过期会话 + 过期孤儿目录。返回回收的暂存目录数。</summary>
    public int Cleanup()
    {
        lock (_gate)
        {
            var removed = 0;
            if (_session is { } session && IsExpired(session, _clock()))
            {
                DropSessionLocked();
                removed++;
                _log?.Info("history staging: 写入会话超过保留期，未提交暂存已清掉");
            }

            return removed + RecoverOrphansLocked(force: false);
        }
    }

    /// <summary>
    /// 回收未提交暂存。<paramref name="force"/> 为 <c>true</c> 时不看 mtime（Worker 启动时用：
    /// 上一个进程留下的暂存一律是孤儿）；否则只回收超过保留期的目录。
    /// </summary>
    public int RecoverOrphans(bool force = false)
    {
        lock (_gate)
        {
            return RecoverOrphansLocked(force);
        }
    }

    // ── 内部 ────────────────────────────────────────────────────────────────

    private int RecoverOrphansLocked(bool force)
    {
        if (!Directory.Exists(_stageDirectory)) return 0;
        var now = _clock();
        var removed = 0;
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(_stageDirectory))
            {
                if (_session is { } session && string.Equals(Path.GetFileName(directory), session.BatchId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!force && NewestWriteTime(directory) is { } newest && now - newest < _retention) continue;
                Directory.Delete(directory, recursive: true);
                removed++;
                _log?.Info($"history staging: 回收未提交暂存 {Path.GetFileName(directory)}");
            }

            // 旧布局散落的单文件也一并回收，免得诊断包里出现无主的 .chunk。
            foreach (var file in Directory.EnumerateFiles(_stageDirectory))
            {
                if (!force && now - File.GetLastWriteTimeUtc(file) < _retention) continue;
                File.Delete(file);
                removed++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Warn($"history staging: 回收暂存失败：{ex.Message}");
        }

        return removed;
    }

    private string ReadChunksLocked(Session session)
    {
        var builder = new StringBuilder((int)Math.Min(session.Bytes, 1 << 20));
        for (var index = 0; index < session.NextIndex; index++)
        {
            builder.Append(File.ReadAllText(ChunkPath(session.BatchId, index), NoBom));
        }

        return builder.ToString();
    }

    private GachaParseResult Parse(string payload, string sourceNamespace)
        => sourceNamespace switch
        {
            "json-v1" => GachaParser.ParseJson(payload, _scope.RegionId, sourceNamespace),
            "csv-v1" => GachaParser.ParseCsv(payload, _scope.RegionId, sourceNamespace),
            _ => GachaParser.ParseAuto(payload, _scope.RegionId),
        };

    private void DropSessionLocked()
    {
        if (_session is not { } session) return;
        _session = null;
        try
        {
            var directory = BatchDirectory(session.BatchId);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 删不掉不算失败：目录由 Cleanup/RecoverOrphans 按 mtime 兜底回收。
            _log?.Warn($"history staging: 暂存目录未能删除（{session.BatchId}）：{ex.Message}");
        }
    }

    private void ResetDirectoryLocked(string batchId)
    {
        var directory = BatchDirectory(batchId);
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        Directory.CreateDirectory(directory);
    }

    private string BatchDirectory(string batchId) => Path.Combine(_stageDirectory, batchId);

    private string ChunkPath(string batchId, int chunkIndex)
        => Path.Combine(BatchDirectory(batchId), chunkIndex.ToString("D6", CultureInfo.InvariantCulture) + ".chunk");

    private bool IsExpired(Session session, DateTimeOffset now) => now - session.TouchedAt >= _retention;

    private static bool SameDeclaration(HistoryStageDeclaration left, HistoryStageDeclaration right)
        => AccountPaths.IsSameScope(left.Scope, right.Scope)
            && left.Generation == right.Generation
            && left.ExpectedCount == right.ExpectedCount
            && string.Equals(left.ExpectedDigest, right.ExpectedDigest, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.SourceNamespace, right.SourceNamespace, StringComparison.Ordinal);

    private static DateTimeOffset? NewestWriteTime(string directory)
    {
        try
        {
            var newest = Directory.GetLastWriteTimeUtc(directory);
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                var stamp = File.GetLastWriteTimeUtc(file);
                if (stamp > newest) newest = stamp;
            }

            return new DateTimeOffset(newest, TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 拿不到时间就当「不知道」，交给 force 路径或人工清理；不在这里删目录。
            return null;
        }
    }

    /// <summary>批次 ID 进目录名：只允许字母数字与 <c>-_.</c>，挡住 <c>..</c> 与路径分隔符。</summary>
    private static bool IsValidBatchId(string? batchId)
    {
        if (string.IsNullOrEmpty(batchId) || batchId.Length > 64) return false;
        if (batchId is "." or "..") return false;
        foreach (var c in batchId)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')) return false;
        }

        return true;
    }

    /// <summary>一次暂存的会话状态（只活在进程里；磁盘上只有块文件）。</summary>
    private sealed class Session(string batchId, HistoryStageDeclaration declaration, DateTimeOffset startedAt)
    {
        public string BatchId { get; } = batchId;

        public HistoryStageDeclaration Declaration { get; } = declaration;

        public DateTimeOffset TouchedAt { get; set; } = startedAt;

        public int NextIndex { get; set; }

        public long Bytes { get; set; }
    }
}
