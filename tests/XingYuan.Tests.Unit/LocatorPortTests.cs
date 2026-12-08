using System.Net;
using System.Net.Sockets;
using MapApp;
using XingYuan.App.Services;
using Xunit;

namespace XingYuan.Tests.Unit;

public class LocatorPortTests
{
    [Fact] public void StartFallsBackWhenDefaultPortIsOccupied()
    {
        var blockers = new List<TcpListener>();
        try
        {
            // 只占用第一个空闲候选端口：验证 App 会回退到下一个端口，而不是静默不监听。
            // 如果所有候选端口都被外部进程（如用户开着的 App）占着，就只能验证"全部占用"的分支。
            int occupied = -1;
            foreach (int port in LocatorClient.DefaultPorts)
            {
                var listener = TryBind(port);
                if (listener == null) continue;
                blockers.Add(listener);
                occupied = port;
                break;
            }

            using var client = new LocatorClient(CreateDataDir());
            bool started = client.Start();

            if (occupied < 0)
            {
                Assert.False(started);
                Assert.True(client.PortUnavailable);
                return;
            }

            Assert.True(started);
            Assert.NotEqual(occupied, client.Port);
            Assert.Contains(client.Port, LocatorClient.DefaultPorts);
            Assert.False(client.PortUnavailable);
            Assert.True(client.Running);
            Assert.Equal($"http://127.0.0.1:{client.Port}/position", client.PostUrl);
        }
        finally { StopAll(blockers); }
    }

    [Fact] public void StartReportsPortUnavailableWhenEveryCandidateIsBusy()
    {
        var blockers = new List<TcpListener>();
        try
        {
            foreach (int port in LocatorClient.DefaultPorts)
            {
                var listener = TryBind(port);
                if (listener != null) blockers.Add(listener);
            }

            using var client = new LocatorClient(CreateDataDir());
            Assert.False(client.Start());
            Assert.True(client.PortUnavailable);
            Assert.False(client.Running);
            Assert.NotNull(client.ListenError);
            // 没有监听成功时不允许拉起定位器（否则数据会推给占用端口的另一个实例）
            Assert.False(client.StartLocatorProcess());
        }
        finally { StopAll(blockers); }
    }

    [Fact] public void DataDirIsWritableAndOutsideInstallDirectory()
    {
        using var client = new LocatorClient();
        Assert.True(Directory.Exists(client.DataDir));
        Assert.EndsWith(Path.Combine("XingYuan", "locator"), client.DataDir, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Path.Combine(client.DataDir, "locator.log"), client.LogPath);
        Assert.DoesNotContain(AppContext.BaseDirectory, client.DataDir, StringComparison.OrdinalIgnoreCase);
    }

    [Fact] public void ExplicitDataDirIsHonored()
    {
        string dir = CreateDataDir();
        using var client = new LocatorClient(dir);
        Assert.Equal(dir, client.DataDir);
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public void LocatorArgumentsIncludeProcessPostUrlAndDataDir()
    {
        string args = LocatorClient.BuildLocatorArguments(
            @"C:\app\locator\navpos3.py",
            " --proc \"azurpromilia\"",
            "http://127.0.0.1:17778/position",
            @"C:\Users\tester\AppData\Local\XingYuan\locator");

        Assert.Contains("-u \"C:\\app\\locator\\navpos3.py\"", args);
        Assert.Contains("--fps 25", args);
        Assert.Contains("--proc \"azurpromilia\"", args);
        Assert.Contains("--post", args);
        Assert.Contains("--post-url \"http://127.0.0.1:17778/position\"", args);
        Assert.Contains("--data-dir \"C:\\Users\\tester\\AppData\\Local\\XingYuan\\locator\"", args);
    }

    [Fact]
    public void StopPreventsLaterEnsureStarted()
    {
        var service = new LocatorService();
        service.Stop();
        service.EnsureStarted();

        Assert.False(service.IsStarted);
        Assert.Equal("定位器已停止", service.StatusText);
        service.Dispose();
    }

    private static string CreateDataDir()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "locator-data-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static TcpListener? TryBind(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        try { listener.Start(); return listener; }
        catch (SocketException) { return null; }
    }

    private static void StopAll(List<TcpListener> listeners)
    {
        foreach (var l in listeners)
        {
            try { l.Stop(); } catch { }
        }
    }
}
