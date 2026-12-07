using NetMonitor.Core.Formatting;
using Xunit;

namespace NetMonitor.Tests;

public sealed class ByteSizeFormatterTests
{
    [Theory]
    [InlineData(0L, "0 B")]
    [InlineData(512L, "512 B")]
    [InlineData(1024L, "1 KB")]
    [InlineData(1024L * 1024L, "1 MB")]
    [InlineData(1024L * 1024L * 1024L, "1 GB")]
    public void FormatBytes_UsesBinaryUnits(long bytes, string expected)
    {
        Assert.Equal(expected, ByteSizeFormatter.FormatBytes(bytes));
    }

    [Fact]
    public void FormatRate_AppendsPerSecondSuffix()
    {
        Assert.Equal("0 B/s", ByteSizeFormatter.FormatRate(0d));
        Assert.Equal("1 KB/s", ByteSizeFormatter.FormatRate(1024d));
    }

    [Fact]
    public void FormatRate_GuardsAgainstNaNAndInfinity()
    {
        Assert.Equal("0 B/s", ByteSizeFormatter.FormatRate(double.NaN));
        Assert.Equal("0 B/s", ByteSizeFormatter.FormatRate(double.PositiveInfinity));
        Assert.Equal("0 B/s", ByteSizeFormatter.FormatRate(-100d));
    }
}
