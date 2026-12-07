using NetMonitor.Core.Accounting;
using Xunit;

namespace NetMonitor.Tests;

public sealed class CounterDeltaMeterTests
{
    [Fact]
    public void FirstObserveOnlyEstablishesBaseline()
    {
        var meter = new CounterDeltaMeter();

        long delta = meter.Observe(1_000);

        Assert.Equal(0, delta);
        Assert.True(meter.HasBaseline);
        Assert.Equal(0, meter.Accumulated);
    }

    [Fact]
    public void SecondObserveReturnsDifference()
    {
        var meter = new CounterDeltaMeter();
        meter.Observe(1_000);

        long delta = meter.Observe(3_500);

        Assert.Equal(2_500, delta);
        Assert.Equal(2_500, meter.Accumulated);
    }

    [Fact]
    public void CounterResetYieldsZeroInsteadOfNegative()
    {
        var meter = new CounterDeltaMeter();
        meter.Observe(10_000);

        // 网卡禁用重启用 / 系统休眠唤醒都会让计数器归零
        long delta = meter.Observe(200);

        Assert.Equal(0, delta);
        Assert.Equal(0, meter.Accumulated);
    }

    [Fact]
    public void RateIsZeroWhenIntervalIsNotPositive()
    {
        Assert.Equal(0d, CounterDeltaMeter.ToRate(1_000, TimeSpan.Zero));
        Assert.Equal(0d, CounterDeltaMeter.ToRate(1_000, TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void RateDividesByElapsedSeconds()
    {
        Assert.Equal(500d, CounterDeltaMeter.ToRate(1_000, TimeSpan.FromSeconds(2)));
        Assert.Equal(1_000d, CounterDeltaMeter.ToRate(1_000, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void RateIsZeroForNonPositiveDelta()
    {
        Assert.Equal(0d, CounterDeltaMeter.ToRate(0, TimeSpan.FromSeconds(1)));
        Assert.Equal(0d, CounterDeltaMeter.ToRate(-5, TimeSpan.FromSeconds(1)));
    }
}
