using NetMonitor.Core.Accounting;
using NetMonitor.Core.Models;
using Xunit;

namespace NetMonitor.Tests;

public sealed class TrafficStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Add_KeyedByProcessIdentity_NotByPidAlone()
    {
        var store = new TrafficStore();

        // 同一个 PID、不同的创建时间 = 两个不同的进程实例（PID 复用）
        var first = new ProcessKey(100, 1_000);
        var second = new ProcessKey(100, 2_000);

        store.Add(first, 100, 0, Now);
        store.Add(second, 50, 0, Now);

        ProcessTrafficTick[] ticks = store.Snapshot();

        Assert.Equal(2, ticks.Length);
        Assert.Equal(100, ticks.Single(t => t.Key == first).UploadBytes);
        Assert.Equal(50, ticks.Single(t => t.Key == second).UploadBytes);
    }

    [Fact]
    public void Add_AccumulatesBothDirections()
    {
        var store = new TrafficStore();
        var key = new ProcessKey(100, 1_000);

        store.Add(key, 10, 20, Now);
        store.Add(key, 5, 7, Now);

        ProcessTrafficTick tick = store.Snapshot().Single();
        Assert.Equal(15, tick.UploadBytes);
        Assert.Equal(27, tick.DownloadBytes);
    }

    [Fact]
    public void Add_IgnoresNonPositiveValues()
    {
        var store = new TrafficStore();

        store.Add(new ProcessKey(1, 1), 0, 0, Now);

        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void Add_RecordsFirstOnlineOnce()
    {
        var store = new TrafficStore();
        var key = new ProcessKey(1, 1);
        DateTimeOffset later = Now.AddMinutes(5);

        store.Add(key, 1, 0, Now);
        store.Add(key, 1, 0, later);

        Assert.Equal(Now, store.Snapshot().Single().FirstOnlineAt);
    }

    [Fact]
    public void Snapshot_ReturnsIndependentCopy()
    {
        var store = new TrafficStore();
        var key = new ProcessKey(1, 1);
        store.Add(key, 10, 0, Now);

        ProcessTrafficTick[] first = store.Snapshot();
        store.Add(key, 90, 0, Now);
        ProcessTrafficTick[] second = store.Snapshot();

        Assert.Equal(10, first.Single().UploadBytes);
        Assert.Equal(100, second.Single().UploadBytes);
    }

    [Fact]
    public void Prune_RemovesKeysRejectedByPredicate()
    {
        var store = new TrafficStore();
        var alive = new ProcessKey(1, 1);
        var dead = new ProcessKey(2, 2);

        store.Add(alive, 1, 0, Now);
        store.Add(dead, 1, 0, Now);

        int removed = store.Prune(key => key == alive);

        Assert.Equal(1, removed);
        Assert.Equal(alive, store.Snapshot().Single().Key);
    }

    [Fact]
    public void DroppedEvents_Accumulates()
    {
        var store = new TrafficStore();

        store.AddDroppedEvents(3);
        store.AddDroppedEvents(2);

        Assert.Equal(5, store.DroppedEvents);
    }
}
