using XingYuan.Core.Windowing;
using XingYuan.Worker.Capture;
using Xunit;

namespace XingYuan.Tests.Unit;

/// <summary>帧缓冲池的租约 / 归还 / 池满丢帧行为。纯内存测试，不碰桌面、不碰真实窗口。</summary>
public class FrameBufferPoolTests
{
    [Fact]
    public void RentReturnsExactSizedBuffer()
    {
        var pool = new FrameBufferPool(4);
        Assert.True(pool.TryRent(1024, out var lease));
        using (lease) Assert.Equal(1024, lease!.Buffer.Length);
    }

    [Fact]
    public void NegativeSizeIsRejected()
    {
        var pool = new FrameBufferPool(4);
        Assert.Throws<ArgumentOutOfRangeException>(() => pool.TryRent(-1, out _));
    }

    [Fact]
    public void ReturnedBufferIsReusedInsteadOfReallocated()
    {
        var pool = new FrameBufferPool(4);
        Assert.True(pool.TryRent(4096, out var first));
        var buffer = first!.Buffer;
        first.Dispose();

        Assert.True(pool.TryRent(4096, out var second));
        using (second) Assert.Same(buffer, second!.Buffer);
        Assert.Equal(0, pool.DroppedCount);
    }

    [Fact]
    public void DisposeIsIdempotent()
    {
        var pool = new FrameBufferPool(2);
        Assert.True(pool.TryRent(16, out var lease));
        lease!.Dispose();
        lease.Dispose(); // 二次归还不能把同一块缓冲放回空闲表两次

        Assert.True(pool.TryRent(16, out var a));
        Assert.True(pool.TryRent(16, out var b));
        using (a) using (b) Assert.NotSame(a!.Buffer, b!.Buffer);
    }

    [Fact]
    public void PoolReusesBufferOnlyForMatchingSize()
    {
        var pool = new FrameBufferPool(4);
        Assert.True(pool.TryRent(64, out var small));
        small!.Dispose();

        Assert.True(pool.TryRent(128, out var large));
        using (large) Assert.Equal(128, large!.Buffer.Length);
    }

    /// <summary>
    /// 回归测试：池满时绝不能回收消费者仍持有的缓冲。
    /// 持有第一个租约不放，强制池满后再租借，断言第一个租约的缓冲未被覆盖/回收。
    /// </summary>
    [Fact]
    public void PoolFullNeverReclaimsBufferStillHeldByConsumer()
    {
        var pool = new FrameBufferPool(1);
        Assert.True(pool.TryRent(512, out var held));
        var heldBuffer = held!.Buffer;
        Array.Fill(heldBuffer, (byte)0xAB);

        // 消费者仍持有 held（未 Dispose）；池已满。
        Assert.False(pool.TryRent(512, out var extra));
        Assert.Null(extra);

        // held 必须继续独占原缓冲，且内容未被新帧覆盖。
        Assert.Same(heldBuffer, held.Buffer);
        Assert.Equal(512, held.Buffer.Length);
        Assert.All(held.Buffer, b => Assert.Equal(0xAB, b));
        Assert.Equal(1, pool.DroppedCount);

        // 归还后才能再次租借，且复用同一块缓冲。
        held.Dispose();
        Assert.True(pool.TryRent(512, out var next));
        using (next) Assert.Same(heldBuffer, next!.Buffer);
    }

    [Fact]
    public void PoolFullDropsFrameInsteadOfGrowingUnbounded()
    {
        var pool = new FrameBufferPool(3);
        var leases = new List<FrameBufferPool.Lease>();
        for (var i = 0; i < 3; i++)
        {
            Assert.True(pool.TryRent(256, out var lease));
            leases.Add(lease!);
        }
        Assert.Equal(0, pool.DroppedCount);
        Assert.Equal(3, pool.TotalCount);

        // 第 4 次：池满且无空闲缓冲 → 丢帧，不分配、不覆盖在途缓冲。
        for (var i = 0; i < 5; i++)
        {
            Assert.False(pool.TryRent(256, out var extra));
            Assert.Null(extra);
        }
        Assert.Equal(5, pool.DroppedCount);
        Assert.Equal(3, pool.TotalCount); // 总量不增长
        Assert.Equal(3, pool.InFlightCount);

        foreach (var lease in leases) Assert.Equal(256, lease.Buffer.Length);
        foreach (var lease in leases) lease.Dispose();
    }

    [Fact]
    public void FreeBufferOfWrongSizeIsReallocatedWithoutGrowingTotal()
    {
        var pool = new FrameBufferPool(2);
        Assert.True(pool.TryRent(64, out var a));
        Assert.True(pool.TryRent(64, out var b));
        a!.Dispose(); // 空闲表里有一块 64，池已达上限

        // 请求不同尺寸：回收空闲槽位重新分配，总量仍为 2，且在途租约不受影响。
        Assert.True(pool.TryRent(128, out var c));
        using (c)
        {
            Assert.Equal(128, c!.Buffer.Length);
            Assert.Equal(2, pool.TotalCount);
            Assert.Equal(2, pool.InFlightCount); // b 与 c 都在途
            Assert.Equal(64, b!.Buffer.Length);  // b 的缓冲未被回收或覆盖
            Assert.NotSame(b.Buffer, c.Buffer);
        }
        b.Dispose();
    }

    [Fact]
    public void DroppedCountOnlyGrowsWhenPoolIsExhausted()
    {
        var pool = new FrameBufferPool(2);
        for (var i = 0; i < 10; i++)
        {
            Assert.True(pool.TryRent(32, out var lease));
            using (lease) Assert.Equal(32, lease!.Buffer.Length);
        }
        // 正常租借/归还循环不产生丢帧。
        Assert.Equal(0, pool.DroppedCount);
    }

    [Fact]
    public void NonPositiveMaxInFlightFallsBackToDefault()
    {
        var pool = new FrameBufferPool(0);
        var leases = new List<FrameBufferPool.Lease>();
        for (var i = 0; i < 4; i++)
        {
            Assert.True(pool.TryRent(8, out var lease));
            leases.Add(lease!);
        }
        Assert.Equal(0, pool.DroppedCount); // 默认 4 块，恰好够用
        foreach (var lease in leases) lease.Dispose();
    }
}

/// <summary>窗口几何换算。全部基于注入的矩形，不依赖真实桌面或真实窗口。</summary>
public class GameWindowInfoTests
{
    private static GameWindowInfo Info(int w, int h, int dpi, int x = 0, int y = 0) =>
        new(0x1234, 4321, "azurpromilia", "蓝色星原", w, h, dpi, x, y);

    [Fact]
    public void DetectedRequiresHandleAndProcessName()
    {
        Assert.True(Info(1920, 1080, 96).IsDetected);
        Assert.False(new GameWindowInfo(0, 1, "azurpromilia", "t", 1, 1, 96, 0, 0).IsDetected);
        Assert.False(new GameWindowInfo(1, 1, "", "t", 1, 1, 96, 0, 0).IsDetected);
    }

    [Theory]
    [InlineData(96, 1.0)]
    [InlineData(144, 1.5)]
    [InlineData(192, 2.0)]
    public void DpiScaleFollowsDpi(int dpi, double expected)
        => Assert.Equal(expected, Info(1920, 1080, dpi).DpiScale, 6);

    [Theory]
    [InlineData(0)]
    [InlineData(-96)]
    public void InvalidDpiFallsBackToOne(int dpi)
        => Assert.Equal(1.0, Info(1920, 1080, dpi).DpiScale);

    [Fact]
    public void ScaledSizeUsesDpiScale()
    {
        var info = Info(3840, 2160, 144);
        Assert.Equal(2560, info.ScaledWidth);
        Assert.Equal(1440, info.ScaledHeight);
    }

    [Fact]
    public void ScaledSizeAtHundredPercentIsIdentity()
    {
        var info = Info(1920, 1080, 96);
        Assert.Equal(1920, info.ScaledWidth);
        Assert.Equal(1080, info.ScaledHeight);
    }

    [Fact]
    public void ClientScreenRectCombinesOriginAndClientSize()
    {
        var info = Info(1920, 1080, 96, 100, 50);
        Assert.Equal((100, 50, 2020, 1130), info.ClientScreenRect);
    }

    [Fact]
    public void NegativeOriginIsPreservedForSecondaryMonitors()
    {
        var info = Info(1920, 1080, 96, -1920, -200);
        Assert.Equal((-1920, -200, 0, 880), info.ClientScreenRect);
    }

    [Fact]
    public void RecordEqualityComparesAllIdentityFields()
    {
        Assert.Equal(Info(1920, 1080, 96, 10, 20), Info(1920, 1080, 96, 10, 20));
        Assert.NotEqual(Info(1920, 1080, 96, 10, 20), Info(1920, 1080, 96, 10, 21));
    }
}
