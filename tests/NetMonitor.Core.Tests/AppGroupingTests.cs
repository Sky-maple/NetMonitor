using NetMonitor.Core.Accounting;
using NetMonitor.Core.Models;
using Xunit;

namespace NetMonitor.Tests;

public sealed class AppGroupingTests
{
    [Theory]
    [InlineData("svchost.exe", @"C:\Windows\System32\svchost.exe", false, AppCategory.System)]
    [InlineData("System", null, false, AppCategory.System)]
    [InlineData("csrss", @"C:\Windows\System32\csrss.exe", false, AppCategory.System)]
    [InlineData("explorer", @"C:\Windows\explorer.exe", false, AppCategory.System)]
    [InlineData("something", @"C:\Windows\System32\random.exe", false, AppCategory.System)]
    [InlineData("chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", false, AppCategory.User)]
    [InlineData("WXWork", @"C:\Users\Sky\AppData\Roaming\Tencent\WXWork.exe", false, AppCategory.User)]
    [InlineData("custom", @"D:\Tools\custom.exe", false, AppCategory.Unknown)]
    [InlineData("unknown", null, false, AppCategory.Unknown)]
    [InlineData("random", @"D:\Tools\random.exe", true, AppCategory.System)]
    public void Categorize_按路径与标志分类(string name, string? path, bool isSystem, AppCategory expected)
        => Assert.Equal(expected, AppCategorizer.Categorize(name, path, isSystem));

    [Theory]
    [InlineData("svchost.exe", @"C:\Windows\System32\svchost.exe", true)]
    [InlineData("System", null, true)]
    [InlineData("lsass", @"C:\Windows\System32\lsass.exe", true)]
    [InlineData("csrss.exe", @"C:\Windows\System32\csrss.exe", true)]
    [InlineData("chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", false)]
    [InlineData("explorer", @"C:\Windows\explorer.exe", false)]
    public void IsCritical_仅保护关键系统进程(string name, string? path, bool expected)
        => Assert.Equal(expected, AppCategorizer.IsCritical(name, path));

    [Fact]
    public void Build_同一路径多PID合并为一条软件()
    {
        var processes = new[]
        {
            Proc(100, "chrome", @"C:\Program Files\Chrome\chrome.exe", 100, 50),
            Proc(101, "chrome", @"c:\program files\chrome\chrome.exe", 200, 80), // 大小写不同也应合并
            Proc(102, "msedge", @"C:\Program Files\Edge\msedge.exe", 30, 20),
            Proc(103, "nosystem", null, 999, 999),
        };

        IReadOnlyList<AppGroup> groups = AppGrouper.Build(processes);

        Assert.Equal(2, groups.Count); // 无路径的被跳过
        AppGroup chrome = groups.Single(g => g.Name == "chrome");
        Assert.Equal(2, chrome.InstanceCount);
        Assert.Equal(300, chrome.UploadBytesPerSecond);
        Assert.Equal(130, chrome.DownloadBytesPerSecond);
        Assert.Equal(AppCategory.User, chrome.Category);
    }

    [Fact]
    public void Build_关键进程标记正确()
    {
        IReadOnlyList<AppGroup> groups = AppGrouper.Build(new[]
        {
            Proc(4, "System", null, 0, 0),
            Proc(900, "svchost", @"C:\Windows\System32\svchost.exe", 0, 0),
        });

        Assert.All(groups, g =>
        {
            Assert.True(g.IsCritical);
            Assert.Equal(AppCategory.System, g.Category);
        });
    }

    [Fact]
    public void SpeedPresets_档位单调递增且查询正确()
    {
        for (int i = 1; i < SpeedPresets.All.Count; i++)
        {
            Assert.True(SpeedPresets.All[i].BytesPerSecond > SpeedPresets.All[i - 1].BytesPerSecond);
        }

        Assert.Equal(1024L * 1024, SpeedPresets.BytesPerSecondOf("1 MB/s"));
        Assert.Equal(1024L * 1024, SpeedPresets.BytesPerSecondOf("不存在的档位")); // 回退默认值
    }

    private static ProcessSnapshot Proc(int pid, string name, string? path, double up, double down)
        => new(
            new ProcessKey(pid, 1000),
            name,
            path,
            null,
            null,
            null,
            (long)up,
            (long)down,
            up,
            down,
            1,
            false,
            false);
}
