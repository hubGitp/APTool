using System.Diagnostics;
using System.Net.Http;
using System.Text;
using MapApp;
using Xunit;

namespace XingYuan.Tests.Integration;

/// <summary>
/// 假定位包端到端：真实起一个 LocatorClient 的 HTTP 监听，用 HTTP POST 推定位包与失败包，
/// 验证解析、失败包不覆盖最近位置、失败原因映射。不拉起 Python 定位器。
/// </summary>
public class LocatorHttpTests
{
    [Fact] public async Task PositionPushIsParsedAndFailureFrameKeepsLastFix()
    {
        string dataDir = Path.Combine(AppContext.BaseDirectory, "locator-http-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);

        using var client = new LocatorClient(dataDir);
        Assert.True(client.Start(), client.ListenError ?? "监听失败");

        using var http = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{client.Port}"),
            Timeout = TimeSpan.FromSeconds(5),
        };

        // 1) 定位包
        var ok = await PostAsync(http, "/position",
            "{\"map\":\"100\",\"x\":2048.5,\"y\":1024.25,\"facing\":90.0,\"view\":90.0,\"state\":\"track\"}");
        Assert.Equal(System.Net.HttpStatusCode.OK, ok.StatusCode);

        Assert.True(await WaitFor(() => client.LatestStamp >= 1), "没有收到定位包");
        var pos = client.Latest;
        Assert.NotNull(pos);
        Assert.Equal("100", pos!.Map);
        Assert.Equal(2048.5, pos.X, 3);
        Assert.Equal(1024.25, pos.Y, 3);
        Assert.Equal(90.0, pos.Facing, 3);
        Assert.Equal("track", pos.State);
        Assert.Null(client.LastWhy);

        long fixStamp = client.LatestStamp;
        double fixedX = pos.X;

        // 2) 失败包：不能把最近一次定位覆盖成 0,0
        var fail = await PostAsync(http, "/position",
            "{\"ok\":false,\"why\":\"window\",\"winproc\":\"game.exe\",\"wintitle\":\"Azur\",\"winw\":1920,\"winh\":1080," +
            "\"frame\":\"lastfail.png\",\"frame_t\":1730000000}");
        Assert.Equal(System.Net.HttpStatusCode.OK, fail.StatusCode);

        Assert.True(await WaitFor(() => client.LastWhy != null), "没有收到失败包");
        Assert.Equal("window", client.LastWhy);
        Assert.Equal("找不到游戏窗口", LocatorClient.DescribeFailure(client.LastWhy));
        Assert.Equal("game.exe", client.LastFail.Proc);
        Assert.Equal(1920, client.LastFail.W);
        Assert.Equal(1080, client.LastFail.H);
        Assert.Equal("lastfail.png", client.LastFail.Frame);
        Assert.True(client.FailureStamp >= 1);

        Assert.NotNull(client.Latest);
        Assert.Equal(fixedX, client.Latest!.X, 3);
        Assert.Equal(fixStamp, client.LatestStamp);

        // 3) 未知路径返回 404，服务仍然存活
        var notFound = await PostAsync(http, "/unknown", "{}");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, notFound.StatusCode);
        Assert.True(client.Running);
    }

    [Fact] public async Task KeepAliveConnectionServesMultiplePushes()
    {
        string dataDir = Path.Combine(AppContext.BaseDirectory, "locator-http-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);

        using var client = new LocatorClient(dataDir);
        Assert.True(client.Start(), client.ListenError ?? "监听失败");

        using var http = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{client.Port}"),
            Timeout = TimeSpan.FromSeconds(5),
        };

        for (int i = 1; i <= 5; i++)
        {
            var resp = await PostAsync(http, "/position",
                $"{{\"map\":\"101\",\"x\":{100 * i},\"y\":{50 * i},\"facing\":0,\"view\":0,\"state\":\"track\"}}");
            Assert.Equal(System.Net.HttpStatusCode.OK, resp.StatusCode);
        }

        Assert.True(await WaitFor(() => client.LatestStamp >= 5), "keep-alive 连接没有收到全部推送");
        Assert.Equal(500, client.Latest!.X, 3);
        Assert.Equal(250, client.Latest.Y, 3);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient http, string path, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await http.PostAsync(path, content);
    }

    private static async Task<bool> WaitFor(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return true;
            await Task.Delay(20);
        }
        return condition();
    }
}
