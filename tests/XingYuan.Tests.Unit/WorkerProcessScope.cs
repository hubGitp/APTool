using System.Diagnostics;

namespace XingYuan.Tests.Unit;

/// <summary>
/// 测试用 Worker 进程隔离：只观测/清理「本次测试新增」的 Worker 进程，
/// 绝不影响用户已经开着的 App 所拉起的真实 Worker。
/// </summary>
public sealed class WorkerProcessScope : IDisposable
{
    private readonly HashSet<int> baseline;

    public WorkerProcessScope()
    {
        baseline = CurrentWorkerPids();
    }

    /// <summary>测试开始前已存在的 Worker PID（用户自己的进程，必须原样保留）。</summary>
    public IReadOnlyCollection<int> Baseline => baseline;

    private static HashSet<int> CurrentWorkerPids()
    {
        var set = new HashSet<int>();
        foreach (var p in Process.GetProcessesByName("XingYuan.Worker"))
        {
            set.Add(p.Id);
            try { p.Dispose(); } catch { }
        }
        return set;
    }

    /// <summary>本次测试新增（不在基线中）的 Worker PID。</summary>
    public List<int> NewWorkerPids()
    {
        var result = new List<int>();
        foreach (var p in Process.GetProcessesByName("XingYuan.Worker"))
        {
            try { if (!baseline.Contains(p.Id)) result.Add(p.Id); }
            finally { try { p.Dispose(); } catch { } }
        }
        return result;
    }

    /// <summary>本次测试新增的 Worker 数量。</summary>
    public int NewWorkerCount() => NewWorkerPids().Count;

    /// <summary>本次测试是否拉起过 Worker（用于确认前置条件）。</summary>
    public bool StartedAnyWorker() => NewWorkerCount() > 0;

    /// <summary>只清理本次测试新增的 Worker；基线里的用户进程一律不动。</summary>
    public void Dispose()
    {
        foreach (var id in NewWorkerPids())
        {
            try
            {
                using var p = Process.GetProcessById(id);
                if (!p.HasExited) p.Kill(true);
            }
            catch { /* 已退出或无权限，忽略 */ }
        }
    }
}
