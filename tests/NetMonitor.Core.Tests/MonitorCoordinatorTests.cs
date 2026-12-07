using Microsoft.Extensions.Logging.Abstractions;
using NetMonitor.Core.Accounting;
using NetMonitor.Core.Models;
using NetMonitor.Core.Monitoring;
using NetMonitor.Core.Options;
using Xunit;

namespace NetMonitor.Tests;

/// <summary>
/// 监控主循环的口径测试。
/// <para>
/// 这些用例守的是"流量口径"而不是"代码覆盖率"：
/// 首次采样不能出尖峰、计数器重置不能产生天文数字、回环/隧道/过滤层接口不能计入总量、
/// 进程累计要按 (PID, 创建时间) 分开。任何一条破了，UI 上的数字就是错的。
/// </para>
/// </summary>
public sealed class MonitorCoordinatorTests
{
    private const int IfTypeEthernet = 6;
    private const int IfTypeLoopback = 24;
    private const int IfTypeTunnel = 131;

    private readonly FakeClock _clock = new();
    private readonly FakeAdapterReader _adapters = new();
    private readonly FakeConnectionReader _connections = new();
    private readonly FakeProcessScanner _scanner = new();
    private readonly FakeProcessResolver _resolver = new();
    private readonly TrafficStore _store = new();

    private MonitorCoordinator CreateCoordinator()
        => new(
            _adapters,
            _connections,
            _scanner,
            _resolver,
            _store,
            new MonitorOptions(),
            NullLogger<MonitorCoordinator>.Instance,
            health: null,
            clock: _clock);

    private void SetAdapter(ulong luid, ulong inOctets, ulong outOctets, int ifType = IfTypeEthernet, bool isFilter = false)
    {
        _adapters.Samples.Clear();
        _adapters.Samples.Add(new AdapterCounterSample(
            luid,
            (uint)luid,
            "以太网",
            "Test NIC",
            ifType,
            IsUp: true,
            LinkSpeed: 1_000_000_000,
            IsFilterInterface: isFilter,
            InOctets: inOctets,
            OutOctets: outOctets));
    }

    [Fact]
    public void FirstTick_OnlyEstablishesBaseline_NoSpike()
    {
        SetAdapter(1, 10_000, 5_000);
        MonitorCoordinator coordinator = CreateCoordinator();

        coordinator.Tick();

        MonitorSnapshot snapshot = coordinator.Latest!;
        Assert.Equal(0d, snapshot.DownloadBytesPerSecond);
        Assert.Equal(0d, snapshot.UploadBytesPerSecond);
        Assert.Equal(0L, snapshot.DownloadBytesToday);
        Assert.Equal(0L, snapshot.UploadBytesToday);
    }

    [Fact]
    public void SecondTick_ComputesRateFromDelta()
    {
        SetAdapter(1, 10_000, 5_000);
        MonitorCoordinator coordinator = CreateCoordinator();
        coordinator.Tick();

        _clock.Advance(TimeSpan.FromSeconds(1));
        SetAdapter(1, 12_000, 5_500);
        coordinator.Tick();

        MonitorSnapshot snapshot = coordinator.Latest!;
        Assert.Equal(2_000d, snapshot.DownloadBytesPerSecond, 3);
        Assert.Equal(500d, snapshot.UploadBytesPerSecond, 3);
        Assert.Equal(2_000L, snapshot.DownloadBytesToday);
        Assert.Equal(500L, snapshot.UploadBytesToday);
    }

    [Fact]
    public void CounterReset_DoesNotProduceHugeRateOrNegativeTotals()
    {
        SetAdapter(1, 100_000, 50_000);
        MonitorCoordinator coordinator = CreateCoordinator();
        coordinator.Tick();

        _clock.Advance(TimeSpan.FromSeconds(1));
        SetAdapter(1, 200, 200); // 计数器重置（网卡重启）
        coordinator.Tick();

        MonitorSnapshot snapshot = coordinator.Latest!;
        Assert.Equal(0d, snapshot.DownloadBytesPerSecond);
        Assert.Equal(0d, snapshot.UploadBytesPerSecond);
        Assert.Equal(0L, snapshot.DownloadBytesToday);
    }

    [Fact]
    public void LoopbackInterface_IsNotCountedInTotals()
    {
        SetAdapter(2, 10_000, 10_000, ifType: IfTypeLoopback);
        MonitorCoordinator coordinator = CreateCoordinator();
        coordinator.Tick();

        _clock.Advance(TimeSpan.FromSeconds(1));
        SetAdapter(2, 20_000, 20_000, ifType: IfTypeLoopback);
        coordinator.Tick();

        MonitorSnapshot snapshot = coordinator.Latest!;
        Assert.Equal(0d, snapshot.DownloadBytesPerSecond);
        Assert.Equal(0d, snapshot.UploadBytesPerSecond);

        AdapterSnapshot adapter = Assert.Single(snapshot.Adapters);
        Assert.False(adapter.IsIncluded);
    }

    [Fact]
    public void TunnelInterface_IsExcludedByDefault()
    {
        SetAdapter(3, 1_000, 1_000, ifType: IfTypeTunnel);
        MonitorCoordinator coordinator = CreateCoordinator();
        coordinator.Tick();

        _clock.Advance(TimeSpan.FromSeconds(1));
        SetAdapter(3, 9_000, 9_000, ifType: IfTypeTunnel);
        coordinator.Tick();

        Assert.Equal(0d, coordinator.Latest!.DownloadBytesPerSecond);
    }

    [Fact]
    public void FilterInterfaceRows_AreDroppedEntirely()
    {
        // 实机上每块物理网卡会多出 5~6 行过滤层接口，计数器与底层完全相同
        SetAdapter(4, 10_000, 10_000, isFilter: true);
        MonitorCoordinator coordinator = CreateCoordinator();
        coordinator.Tick();

        _clock.Advance(TimeSpan.FromSeconds(1));
        SetAdapter(4, 20_000, 20_000, isFilter: true);
        coordinator.Tick();

        MonitorSnapshot snapshot = coordinator.Latest!;
        Assert.Empty(snapshot.Adapters);
        Assert.Equal(0d, snapshot.DownloadBytesPerSecond);
    }

    [Fact]
    public void ProcessTraffic_IsAttributedToProcessIdentity_AndRatedPerTick()
    {
        var key = new ProcessKey(100, 5_000);
        _resolver.Known[key] = TestData.Identity(100, "chrome");
        _scanner.Pids.Add(100);
        _store.Add(key, 1_000, 0, _clock.UtcNow);

        MonitorCoordinator coordinator = CreateCoordinator();
        coordinator.Tick();

        ProcessSnapshot first = Assert.Single(coordinator.Latest!.Processes);
        Assert.Equal(1_000L, first.UploadBytes);
        Assert.Equal(0d, first.UploadBytesPerSecond); // 第一轮只建基线

        _clock.Advance(TimeSpan.FromSeconds(1));
        _store.Add(key, 1_000, 0, _clock.UtcNow);
        coordinator.Tick();

        ProcessSnapshot second = Assert.Single(coordinator.Latest!.Processes);
        Assert.Equal(2_000L, second.UploadBytes);
        Assert.Equal(1_000d, second.UploadBytesPerSecond, 3);
        Assert.Equal("chrome", second.Name);
    }

    [Fact]
    public void ProcessesWithSamePidButDifferentCreationTime_StaySeparate()
    {
        var oldKey = new ProcessKey(200, 1_000);
        var newKey = new ProcessKey(200, 9_000);

        _resolver.Known[newKey] = TestData.Identity(200, "newprog", 9_000);
        _scanner.Pids.Add(200);

        _store.Add(oldKey, 5_000, 0, _clock.UtcNow);
        _store.Add(newKey, 100, 0, _clock.UtcNow);

        MonitorCoordinator coordinator = CreateCoordinator();
        coordinator.Tick();

        MonitorSnapshot snapshot = coordinator.Latest!;
        Assert.Equal(2, snapshot.Processes.Count);

        ProcessSnapshot oldRow = snapshot.Processes.Single(p => p.Key == oldKey);
        ProcessSnapshot newRow = snapshot.Processes.Single(p => p.Key == newKey);

        // 旧进程已退出、解析不到身份，但仍保留累计值（用兜底名称）
        Assert.Equal(5_000L, oldRow.UploadBytes);
        Assert.True(oldRow.LowConfidence);
        Assert.Equal(100L, newRow.UploadBytes);
        Assert.Equal("newprog", newRow.Name);
    }

    [Fact]
    public void ConnectionCount_IsReportedPerProcessAndInTotal()
    {
        var key = new ProcessKey(300, 5_000);
        _resolver.Known[key] = TestData.Identity(300, "browser");
        _scanner.Pids.Add(300);
        _connections.Items.Add(TestData.Tcp(300, 443));
        _connections.Items.Add(TestData.Tcp(300, 8443));
        _connections.Items.Add(TestData.Tcp(999, 80)); // 不属于任何已知进程

        MonitorCoordinator coordinator = CreateCoordinator();
        coordinator.Tick();

        MonitorSnapshot snapshot = coordinator.Latest!;
        Assert.Equal(3, snapshot.ConnectionCount);

        ProcessSnapshot row = snapshot.Processes.Single(p => p.Key == key);
        Assert.Equal(2, row.ConnectionCount);
    }

    [Fact]
    public void LiveProcessWithoutTraffic_IsStillListed()
    {
        // 需求要求"扫描所有进程"且支持"过滤没有网络活动的进程"，
        // 所以没有流量的进程也必须出现在快照里。
        _resolver.Known[new ProcessKey(400, 5_000)] = TestData.Identity(400, "idle-app");
        _scanner.Pids.Add(400);

        MonitorCoordinator coordinator = CreateCoordinator();
        coordinator.Tick();

        ProcessSnapshot row = Assert.Single(coordinator.Latest!.Processes);
        Assert.Equal(0L, row.UploadBytes);
        Assert.False(row.LowConfidence);
    }

    [Fact]
    public void ActiveAdapter_IsTheOneWithMostTraffic()
    {
        _adapters.Samples.Clear();
        _adapters.Samples.Add(new AdapterCounterSample(10, 10, "以太网", "Realtek", IfTypeEthernet, true, 1_000_000_000, false, 100, 100));
        _adapters.Samples.Add(new AdapterCounterSample(11, 11, "WLAN", "Intel", IfTypeEthernet, true, 100_000_000, false, 100, 100));

        MonitorCoordinator coordinator = CreateCoordinator();
        coordinator.Tick();

        _clock.Advance(TimeSpan.FromSeconds(1));
        _adapters.Samples.Clear();
        _adapters.Samples.Add(new AdapterCounterSample(10, 10, "以太网", "Realtek", IfTypeEthernet, true, 1_000_000_000, false, 100, 100));
        _adapters.Samples.Add(new AdapterCounterSample(11, 11, "WLAN", "Intel", IfTypeEthernet, true, 100_000_000, false, 5_100, 100));

        coordinator.Tick();

        Assert.Equal("WLAN", coordinator.Latest!.ActiveAdapterName);
    }
}
