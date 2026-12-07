using System.Net;
using NetMonitor.Core.Models;
using Xunit;

namespace NetMonitor.Core.Tests;

public sealed class SnapshotWireTests
{
    [Fact]
    public void RoundTrip_Preserves_Three_Layers_And_ProcessKey()
    {
        var key = new ProcessKey(4321, 638700000000000000L);
        var original = new MonitorSnapshot
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(1765110000000),
            Elapsed = TimeSpan.FromMilliseconds(997),
            UploadBytesPerSecond = 1234.5,
            DownloadBytesPerSecond = 6789.1,
            UploadBytesToday = 100_000,
            DownloadBytesToday = 900_000,
            ConnectionCount = 42,
            ActiveAdapterName = "以太网",
            ProcessLevelAvailable = true,
            DegradedReason = null,
            DroppedEvents = 3,
            Adapters = new[]
            {
                new AdapterSnapshot(7, 11, "以太网", "Realtek", 6, true, 1_000_000_000, 100, 200, true),
            },
            Processes = new[]
            {
                new ProcessSnapshot(
                    key, "chrome.exe", @"C:\chrome.exe", "Google Chrome",
                    DateTimeOffset.FromUnixTimeMilliseconds(1765000000000),
                    DateTimeOffset.FromUnixTimeMilliseconds(1765100000000),
                    500, 600, 1.5, 2.5, 7, false, false),
            },
            Connections = new[]
            {
                new ConnectionSnapshot(
                    TransportProtocol.Udp,
                    IpVersion.V6,
                    IPAddress.IPv6Loopback,
                    5353,
                    IPAddress.Parse("::1"),
                    53,
                    "",
                    4321,
                    "chrome.exe",
                    "Google Chrome",
                    @"C:\chrome.exe",
                    10,
                    20,
                    DateTimeOffset.FromUnixTimeMilliseconds(1765100000000),
                    DateTimeOffset.FromUnixTimeMilliseconds(1765110000000),
                    true),
            },
        };

        string json = SnapshotWire.Serialize(original);
        MonitorSnapshot? restored = SnapshotWire.Deserialize(json);

        Assert.NotNull(restored);
        Assert.Equal(original.Timestamp, restored.Timestamp);
        Assert.Equal(original.Elapsed, restored.Elapsed);
        Assert.Equal(original.UploadBytesPerSecond, restored.UploadBytesPerSecond);
        Assert.Equal(original.ActiveAdapterName, restored.ActiveAdapterName);
        Assert.Equal(original.DroppedEvents, restored.DroppedEvents);
        Assert.Equal(key, Assert.Single(restored.Processes).Key);
        Assert.Equal("Google Chrome", Assert.Single(restored.Processes).DisplayName);
        Assert.Equal(IpVersion.V6, Assert.Single(restored.Connections).IpVersion);
        Assert.Equal(IPAddress.IPv6Loopback, Assert.Single(restored.Connections).LocalAddress);
        Assert.Equal(20, Assert.Single(restored.Connections).DownloadBytesEstimated);
        Assert.Equal("以太网", Assert.Single(restored.Adapters).Name);
    }

    [Fact]
    public void Invalid_Json_Returns_Null_Instead_Of_Throwing()
    {
        Assert.Null(SnapshotWire.Deserialize("not json"));

        // 空对象能安全还原成一份"全零"快照，不会抛异常
        MonitorSnapshot? empty = SnapshotWire.Deserialize("{}");
        Assert.NotNull(empty);
        Assert.Empty(empty.Processes);
    }
}
