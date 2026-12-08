using System.Windows.Threading;
using MapApp;

namespace XingYuan.App.Services;

/// <summary>
/// 定位器生命周期与轮询：按需启动（首次进入地图页）、10 Hz 轮询、状态映射、有限重试、App 关闭时停止。
/// <para>轮询本身不分配对象：只有状态位（key）变化时才重建文案，位置变化只触发 <see cref="Changed"/>，
/// 由 <c>MapViewModel</c> 决定是否真的需要刷新界面。</para>
/// </summary>
public sealed class LocatorService : IDisposable
{
    private const int PollMs = 100;
    /// <summary>超过这个时间没有新样本就认为数据过期，不再显示坐标。</summary>
    private const int StaleMs = 3000;

    private readonly LocatorClient client = new();
    private readonly DispatcherTimer timer;

    private long lastStamp = -1;
    private long lastRaisedStamp = -1;
    private long lastSampleAt;
    private int lastKey = -1;
    private bool hadProcess;
    private bool autoRetried;
    private bool disposed;
    /// <summary>Stop 之后不可再启动；防止关闭竞态中异步续体重新拉起定位器。</summary>
    private bool stopped;

    public LocatorService()
    {
        timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(PollMs),
        };
        timer.Tick += OnTick;
    }

    /// <summary>状态或位置发生变化（已回到 UI 线程）。</summary>
    public event Action? Changed;

    /// <summary>是否已经按需启动过（进入地图页才会变成 true）。</summary>
    public bool IsStarted { get; private set; }

    /// <summary>当前是否有可信的实时位置。失败帧、过期数据、越界坐标都算没有。</summary>
    public bool HasPosition { get; private set; }

    /// <summary>最近一次可信位置；没有时为 null（界面据此不画任何坐标）。</summary>
    public PlayerPos? Position { get; private set; }

    public string StatusText { get; private set; } = "定位器未启动";

    /// <summary>需要用户处理的原因（null = 一切正常）。</summary>
    public string? ErrorText { get; private set; }

    public bool CanRestart => IsStarted && !disposed;

    public int Port => client.Port;

    public string LogPath => client.LogPath;

    /// <summary>首次进入地图页时调用：先监听端口，再拉起定位器。重复调用安全。</summary>
    public void EnsureStarted()
    {
        if (disposed || stopped || IsStarted) return;
        IsStarted = true;
        autoRetried = false;

        if (!client.Start())
        {
            ErrorText = client.ListenError ?? "定位端口被占用，无法监听";
            StatusText = "定位端口被占用";
            Raise();
            return;
        }

        StatusText = "正在启动定位器…";
        if (!client.StartLocatorProcess())
        {
            ErrorText = client.LastStartError ?? "定位器启动失败";
            StatusText = "定位器启动失败";
        }
        timer.Start();
        Raise();
    }

    /// <summary>「重新启动定位」入口：重新查找游戏窗口并重新全局定位。</summary>
    public async Task RestartAsync()
    {
        if (disposed || stopped) return;
        IsStarted = true;
        autoRetried = false;
        ErrorText = null;
        StatusText = "正在重新启动定位器…";
        lastKey = -1;
        Raise();

        try
        {
            if (!client.Running && !client.Start())
            {
                ErrorText = client.ListenError ?? "定位端口被占用，无法监听";
                StatusText = "定位端口被占用";
                Raise();
                return;
            }

            if (await client.RestartLocatorProcessAsync())
            {
                StatusText = "等待定位器数据…";
            }
            else
            {
                ErrorText = client.LastStartError ?? "定位器启动失败";
                StatusText = "定位器启动失败";
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("locator", ex, "重启定位器失败");
            ErrorText = "重启定位器失败：" + ex.Message;
            StatusText = "定位器启动失败";
        }

        // 旧样本作废：重启后必须收到新推送才算定位成功
        lastSampleAt = 0;
        lastStamp = client.LatestStamp;
        lastRaisedStamp = lastStamp;
        if (!timer.IsEnabled) timer.Start();
        Raise();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (disposed) return;

        long stamp = client.LatestStamp;
        if (stamp != lastStamp)
        {
            lastStamp = stamp;
            lastSampleAt = Environment.TickCount64;
        }

        bool hasProc = client.HasLocatorProcess;
        string? why = client.LastWhy;
        string? startErr = client.LastStartError;
        bool stale = lastSampleAt != 0 && Environment.TickCount64 - lastSampleAt > StaleMs;

        var pos = client.Latest;
        bool fresh = pos != null && pos.Map.Length > 0 && lastSampleAt != 0 && !stale;
        // 失败帧不覆盖旧位置，但界面也不能拿旧坐标当实时位置，所以失败期间一律不给坐标
        bool failed = why != null;
        HasPosition = fresh && !failed;
        Position = HasPosition ? pos : null;

        int key = (HasPosition ? 1 : 0) | (failed ? 2 : 0) | (hasProc ? 4 : 0)
                  | (startErr != null ? 8 : 0) | (stale ? 16 : 0) | (client.PortUnavailable ? 32 : 0);

        bool stateChanged = key != lastKey;
        if (stateChanged)
        {
            lastKey = key;
            ComposeStatus(why, startErr, hasProc, stale);

            // 定位器异常退出：只自动重试一次，之后交给用户点「重新启动定位」，不无限重启
            if (hadProcess && !hasProc && startErr == null && !autoRetried)
            {
                autoRetried = true;
                _ = RestartAsync();
            }
        }
        hadProcess = hasProc;

        if (stateChanged || stamp != lastRaisedStamp)
        {
            lastRaisedStamp = stamp;
            Raise();
        }
    }

    private void ComposeStatus(string? why, string? startErr, bool hasProc, bool stale)
    {
        if (client.PortUnavailable)
        {
            StatusText = "定位端口被占用";
            ErrorText = client.ListenError ?? "定位端口被占用，无法监听";
            return;
        }
        if (startErr != null)
        {
            // 定位器 3 秒内退出（缺 Python、import 失败、脚本缺失）都会落到这里
            StatusText = "定位器启动失败";
            ErrorText = startErr;
            return;
        }
        if (!hasProc)
        {
            StatusText = "定位器未运行";
            ErrorText = "没有正在运行的定位器进程，请点击「重新启动定位」。";
            return;
        }
        if (why != null)
        {
            string desc = LocatorClient.DescribeFailure(why);
            StatusText = "未定位 · " + desc;
            ErrorText = desc + "。确认游戏窗口可见后，可点击「重新启动定位」重新识别。";
            return;
        }
        if (stale)
        {
            StatusText = "定位数据已过期";
            ErrorText = "超过 3 秒没有收到新的定位数据。";
            return;
        }
        if (HasPosition)
        {
            StatusText = "实时定位中";
            ErrorText = null;
            return;
        }
        StatusText = "等待定位器数据…";
        ErrorText = null;
    }

    /// <summary>停止定位器与监听（App 关闭时调用）。</summary>
    public void Stop()
    {
        if (disposed) return;
        stopped = true;
        timer.Stop();
        try { client.StopLocatorProcess(); } catch { /* 已退出 */ }
        try { client.Dispose(); } catch { /* 忽略 */ }
        HasPosition = false;
        Position = null;
        IsStarted = false;
        StatusText = "定位器已停止";
        Raise();
    }

    public void Dispose()
    {
        if (disposed) return;
        Stop();
        disposed = true;
        timer.Tick -= OnTick;
    }

    private void Raise() => Changed?.Invoke();
}
