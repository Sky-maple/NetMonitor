using System.Net;
using NetMonitor.Core.Accounting;
using NetMonitor.Core.Models;
using Xunit;

namespace NetMonitor.Core.Tests;

public sealed class ConnectionFlowLedgerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 7, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Send_And_Recv_Of_Same_Socket_Aggregate_Into_One_Flow()
    {
        var ledger = new ConnectionFlowLedger();

        // send：本地端口 51000 → 远端 443，上行 100
        ledger.Add(Flow("10.0.0.2", 51000, "1.1.1.1", 443), 100, 0, T0);
        // recv：ETW 字段方向相反，采集层归一化后仍是同一个"本地 → 远端"键，下行 250
        ledger.Add(Flow("10.0.0.2", 51000, "1.1.1.1", 443), 0, 250, T0.AddSeconds(1));

        var rows = ledger.Snapshot(
            new[] { Conn("10.0.0.2", 51000, "1.1.1.1", 443) },
            _ => null,
            T0.AddSeconds(2));

        Assert.Single(rows);
        Assert.Equal(100, rows[0].UploadBytesEstimated);
        Assert.Equal(250, rows[0].DownloadBytesEstimated);
        Assert.True(rows[0].HasByteEstimate);
        Assert.Equal(T0, rows[0].FirstSeenUtc);
        Assert.Equal(T0.AddSeconds(1), rows[0].LastSeenUtc);
    }

    [Fact]
    public void Loose_Match_By_Ports_When_Addresses_Unavailable()
    {
        var ledger = new ConnectionFlowLedger();
        ledger.Add(Flow(string.Empty, 51000, string.Empty, 443), 0, 42, T0);

        var rows = ledger.Snapshot(
            new[] { Conn("10.0.0.2", 51000, "1.1.1.1", 443) },
            _ => null,
            T0);

        Assert.Equal(42, rows[0].DownloadBytesEstimated);
    }

    [Fact]
    public void Unmatched_Connection_Has_Zero_And_Is_Explicitly_Not_Estimated()
    {
        var ledger = new ConnectionFlowLedger();

        var rows = ledger.Snapshot(new[] { Conn("10.0.0.2", 51000, "1.1.1.1", 443) }, _ => null, T0);

        Assert.Single(rows);
        Assert.Equal(0, rows[0].UploadBytesEstimated);
        Assert.False(rows[0].HasByteEstimate);
    }

    [Fact]
    public void Prune_Removes_Stale_Flows_Only()
    {
        var ledger = new ConnectionFlowLedger();
        ledger.Add(Flow("10.0.0.2", 51000, "1.1.1.1", 443), 10, 0, T0);
        ledger.Add(Flow("10.0.0.2", 51001, "1.1.1.1", 80), 20, 0, T0.AddMinutes(10));

        int removed = ledger.Prune(T0.AddMinutes(10), TimeSpan.FromMinutes(5));

        Assert.Equal(1, removed);
        var rows = ledger.Snapshot(
            new[]
            {
                Conn("10.0.0.2", 51000, "1.1.1.1", 443),
                Conn("10.0.0.2", 51001, "1.1.1.1", 80),
            },
            _ => null,
            T0.AddMinutes(10));

        Assert.Equal(0, rows[0].UploadBytesEstimated);
        Assert.False(rows[0].HasByteEstimate);
        Assert.Equal(20, rows[1].UploadBytesEstimated);
    }

    [Fact]
    public void Capacity_Eviction_Is_Counted_Not_Silent()
    {
        var ledger = new ConnectionFlowLedger(128);

        for (int i = 0; i < 200; i++)
        {
            ledger.Add(
                new ConnectionFlowLedger.FlowKey(
                    TransportProtocol.Tcp,
                    IpVersion.V4,
                    1,
                    (ushort)(40000 + i),
                    80,
                    "10.0.0.2",
                    "1.1.1.1"),
                1,
                0,
                T0.AddSeconds(i));
        }

        Assert.True(ledger.DroppedFlows >= 72);
    }

    private static ConnectionFlowLedger.FlowKey Flow(string local, ushort localPort, string remote, ushort remotePort)
        => new(TransportProtocol.Tcp, IpVersion.V4, 1234, localPort, remotePort, local, remote);

    private static ConnectionInfo Conn(string local, ushort localPort, string remote, ushort remotePort)
        => new(
            TransportProtocol.Tcp,
            IpVersion.V4,
            IPAddress.Parse(local),
            localPort,
            IPAddress.Parse(remote),
            remotePort,
            "ESTABLISHED",
            1234);
}
