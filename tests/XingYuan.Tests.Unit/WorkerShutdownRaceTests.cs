using System.Diagnostics;
using XingYuan.App.Services;
using XingYuan.Core.Framework;
using Xunit;

namespace XingYuan.Tests.Unit;

/// <summary>
/// 关闭流程取消/超时后必须继续收尾，不能留下 Worker 进程。
/// 不抢焦点、不弹框、不读写用户真实数据目录。
///
/// 隔离约定：所有观测与清理都只针对「本次测试新增」的 Worker PID，
/// 用户已经开着的 App 所拉起的真实 Worker 一律不碰（见 <see cref="WorkerProcessScope"/>）。
/// </summary>
public class WorkerShutdownRaceTests
{
    /// <summary>
    /// 回归：已取消的 token 传入 StopAsync 时仍必须杀掉本次拉起的 Worker。
    /// 旧实现里 gate.WaitAsync(ct) 在 try 之外，被取消会直接抛出并跳过全部清理，
    /// 既留下孤儿 Worker，又会多释放一次从未获取的信号量。
    /// </summary>
    [Fact]
    public async Task StopAsyncWithCancelledTokenStillKillsWorker()
    {
        using var scope = new WorkerProcessScope();
        var svc = new WorkerService();
        try
        {
            await svc.ConnectAsync();
            Assert.Equal(TaskState.Idle, svc.State); // 确认 Worker 真的在跑
            Assert.True(scope.StartedAnyWorker(), "expected this test to have started a worker");

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try { await svc.StopAsync(graceful: true, cancelled.Token).WaitAsync(TimeSpan.FromSeconds(20)); }
            catch (OperationCanceledException) { /* 允许抛出，但不能留下进程 */ }

            await Task.Delay(1000);
            // 只断言本次新增的 Worker 已全部退出；用户自己的 Worker 不受影响。
            Assert.Empty(scope.NewWorkerPids());
            Assert.Equal(TaskState.Disconnected, svc.State);
        }
        finally
        {
            try { await svc.DisposeAsync(); } catch { }
        }
    }

    /// <summary>已取消 token 下重复关闭也必须安全，且不能多释放信号量。</summary>
    [Fact]
    public async Task RepeatedStopWithCancelledTokenStaysSafe()
    {
        using var scope = new WorkerProcessScope();
        var svc = new WorkerService();
        try
        {
            await svc.ConnectAsync();
            Assert.True(scope.StartedAnyWorker(), "expected this test to have started a worker");

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();

            for (var i = 0; i < 3; i++)
            {
                try { await svc.StopAsync(graceful: true, cancelled.Token).WaitAsync(TimeSpan.FromSeconds(20)); }
                catch (OperationCanceledException) { }
            }

            await Task.Delay(1000);
            Assert.Empty(scope.NewWorkerPids());
        }
        finally
        {
            try { await svc.DisposeAsync(); } catch { }
        }
    }

    /// <summary>取消正在进行的连接：不应继续跑完 3×5 秒重试。</summary>
    [Fact]
    public async Task CancelledConnectTokenDoesNotHang()
    {
        using var scope = new WorkerProcessScope();
        var svc = new WorkerService();
        using var cts = new CancellationTokenSource();
        try
        {
            var sw = Stopwatch.StartNew();
            var connect = Task.Run(() => svc.ConnectAsync(cts.Token));
            await Task.Delay(200);
            cts.Cancel();
            await connect.WaitAsync(TimeSpan.FromSeconds(20));
            sw.Stop();

            Assert.True(sw.Elapsed <= TimeSpan.FromSeconds(10), $"cancelled connect took {sw.Elapsed}");

            // 取消可能落在连接成功之后（连接本来就允许成功），所以这里必须显式停止一次，
            // 再断言本次拉起的 Worker 已被清理干净——断言的是「收尾不留孤儿」，不是「取消必然阻止连接」。
            await svc.StopAsync(graceful: true).WaitAsync(TimeSpan.FromSeconds(20));
            await Task.Delay(500);
            Assert.Empty(scope.NewWorkerPids());
            Assert.Equal(TaskState.Disconnected, svc.State);
        }
        finally
        {
            try { await svc.DisposeAsync(); } catch { }
        }
    }

    /// <summary>正常关闭路径仍然可用（重复关闭幂等）。</summary>
    [Fact]
    public async Task StopAsyncIsIdempotentAndLeavesNoWorker()
    {
        using var scope = new WorkerProcessScope();
        var svc = new WorkerService();
        try
        {
            await svc.ConnectAsync();
            Assert.True(scope.StartedAnyWorker(), "expected this test to have started a worker");

            await svc.StopAsync(graceful: true).WaitAsync(TimeSpan.FromSeconds(20));
            await svc.StopAsync(graceful: false).WaitAsync(TimeSpan.FromSeconds(20));
            await svc.StopAsync(graceful: true, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));

            await Task.Delay(500);
            Assert.Empty(scope.NewWorkerPids());
            Assert.Equal(TaskState.Disconnected, svc.State);
        }
        finally
        {
            try { await svc.DisposeAsync(); } catch { }
        }
    }

    /// <summary>关闭后再重连仍然可用（重复重连不被破坏）。</summary>
    [Fact]
    public async Task ReconnectAfterShutdownStillWorks()
    {
        using var scope = new WorkerProcessScope();
        var svc = new WorkerService();
        try
        {
            await svc.ConnectAsync();
            await svc.StopAsync(graceful: true).WaitAsync(TimeSpan.FromSeconds(20));
            await svc.ConnectAsync();
            Assert.Equal(TaskState.Idle, svc.State);
            Assert.True(scope.StartedAnyWorker(), "expected this test to have started a worker after reconnect");
            await svc.StopAsync(graceful: true).WaitAsync(TimeSpan.FromSeconds(20));

            await Task.Delay(500);
            Assert.Empty(scope.NewWorkerPids());
        }
        finally
        {
            try { await svc.DisposeAsync(); } catch { }
        }
    }

    /// <summary>
    /// Must Fix 2 不变量：连接进行中触发停止，ConnectAsync 不得重新发布 client、不得启动消费任务，
    /// 最终必须是 Disconnected 且本次 Worker 全部退出。
    ///
    /// 关键时序：先等到本次拉起的 Worker 进程真正出现（此时 ConnectAsync 已经记录停止代际并拿到 gate），
    /// 再发起停止——这样停止一定落在「连接中 / 连接已成功但尚未发布 client」的窗口内。
    /// 若不等待就停止，停止可能整体先跑完，随后的连接属于「停止之后的新请求」，允许成功。
    /// </summary>
    [Fact]
    public async Task StopDuringInFlightConnectNeverPublishesClientOrTasks()
    {
        using var scope = new WorkerProcessScope();
        var svc = new WorkerService();
        try
        {
            // 连续多轮，覆盖连接重试与发布两个窗口。
            for (var round = 0; round < 3; round++)
            {
                var connect = Task.Run(() => svc.ConnectAsync());

                var sw = Stopwatch.StartNew();
                while (!scope.StartedAnyWorker() && sw.Elapsed < TimeSpan.FromSeconds(15))
                    await Task.Delay(20);
                Assert.True(scope.StartedAnyWorker(), "worker did not start, cannot cover the in-flight window");

                await svc.StopAsync(graceful: true).WaitAsync(TimeSpan.FromSeconds(20));
                await connect.WaitAsync(TimeSpan.FromSeconds(20));

                // 停止之后不允许回到「已连接」，也不允许残留本次 Worker。
                Assert.Equal(TaskState.Disconnected, svc.State);
                await Task.Delay(300);
                Assert.Empty(scope.NewWorkerPids());
            }
        }
        finally
        {
            try { await svc.DisposeAsync(); } catch { }
        }
    }

    /// <summary>
    /// Must Fix 2 不变量：StopAsync 之后 ConnectAsync 的取消路径不得留下已发布 client。
    /// 连接完成后立刻用已取消 token 关闭，随后再发起一次连接必须能正常成功（重复连接不被破坏）。
    /// </summary>
    [Fact]
    public async Task ConnectAfterForcedStopDoesNotPublishStaleClient()
    {
        using var scope = new WorkerProcessScope();
        var svc = new WorkerService();
        try
        {
            await svc.ConnectAsync();
            Assert.Equal(TaskState.Idle, svc.State);

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try { await svc.StopAsync(graceful: true, cancelled.Token).WaitAsync(TimeSpan.FromSeconds(20)); }
            catch (OperationCanceledException) { }

            // 强制收尾后状态必须是 Disconnected，且没有残留的本次 Worker。
            Assert.Equal(TaskState.Disconnected, svc.State);
            await Task.Delay(500);
            Assert.Empty(scope.NewWorkerPids());

            // 关闭后重连仍然可用。
            await svc.ConnectAsync();
            Assert.Equal(TaskState.Idle, svc.State);
            await svc.StopAsync(graceful: true).WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            try { await svc.DisposeAsync(); } catch { }
        }
    }
}
