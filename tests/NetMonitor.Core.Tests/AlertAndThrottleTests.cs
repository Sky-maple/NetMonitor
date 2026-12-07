using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Alerting;
using NetMonitor.Core.Models;
using NetMonitor.Core.Monitoring;
using NetMonitor.Core.Options;
using NetMonitor.Tests;
using Xunit;

namespace NetMonitor.Core.Tests;

public sealed class AlertAndThrottleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 7, 8, 0, 0, TimeSpan.Zero);
    private static readonly bool[] OnlyTrue = { true };
    private static readonly bool[] TrueThenFalse = { true, false };

    [Fact]
    public void Threshold_Alert_Fires_Once_Per_Cooldown()
    {
        var clock = new FakeClock { UtcNow = T0 };
        var options = new AlertOptions();
        var service = new AlertService(options, clock);

        ProcessSnapshot fast = Process(1, "chrome.exe", 15L * 1024 * 1024, 15L * 1024 * 1024);
        Assert.Single(service.Evaluate(Snapshot(clock.UtcNow, fast)));
        Assert.Empty(service.Evaluate(Snapshot(clock.UtcNow, fast)));

        clock.Advance(TimeSpan.FromSeconds(121));
        Assert.Single(service.Evaluate(Snapshot(clock.UtcNow, fast)));
    }

    [Fact]
    public void New_Process_Alert_Fires_Only_On_First_Seen()
    {
        var clock = new FakeClock { UtcNow = T0 };
        var service = new AlertService(new AlertOptions(), clock);

        ProcessSnapshot fresh = Process(
            2,
            "newtool.exe",
            0,
            0,
            firstOnline: T0.AddSeconds(-5),
            imagePath: @"C:\tools\newtool.exe");

        Assert.Single(service.Evaluate(Snapshot(clock.UtcNow, fresh)));
        Assert.Empty(service.Evaluate(Snapshot(clock.UtcNow, fresh)));
    }

    [Fact]
    public void Unknown_Process_Alert_Fires_For_LowConfidence()
    {
        var clock = new FakeClock { UtcNow = T0 };
        var service = new AlertService(new AlertOptions(), clock);

        ProcessSnapshot unknown = Process(3, "PID 3", 0, 0, lowConfidence: true, imagePath: null);

        IReadOnlyList<AlertEvent> alerts = service.Evaluate(Snapshot(clock.UtcNow, unknown));
        Assert.Contains(alerts, a => a.Id.StartsWith("unknown-process", StringComparison.Ordinal));
    }

    [Fact]
    public void Throttle_Blocks_Then_Releases_After_CoolDown()
    {
        var clock = new FakeClock { UtcNow = T0 };
        var manager = new FakeControlManager();
        manager.RulesForTest.Add(new ControlRule(
            @"C:\tools\app.exe",
            "app",
            ControlMode.Throttled,
            1024 * 1024,
            T0,
            null,
            false));

        var controller = new ThrottleController(manager, clock);
        ProcessSnapshot fast = Process(4, "app.exe", 5L * 1024 * 1024, 5L * 1024 * 1024, imagePath: @"C:\tools\app.exe");
        MonitorSnapshot snapshot = Snapshot(clock.UtcNow, fast);

        controller.Evaluate(snapshot);
        Assert.True(manager.Enforced);
        Assert.Equal(OnlyTrue, manager.EnforcementCalls);

        // 冷却期内保持禁网，不重复切换
        clock.Advance(TimeSpan.FromSeconds(1));
        controller.Evaluate(snapshot);
        Assert.Equal(OnlyTrue, manager.EnforcementCalls);

        // 冷却结束 → 放开探测
        clock.Advance(TimeSpan.FromSeconds(2));
        controller.Evaluate(snapshot);
        Assert.False(manager.Enforced);
        Assert.Equal(TrueThenFalse, manager.EnforcementCalls);
    }

    private static ProcessSnapshot Process(
        int pid,
        string name,
        long upRate,
        long downRate,
        DateTimeOffset? firstOnline = null,
        string? imagePath = @"C:\tmp\app.exe",
        bool lowConfidence = false)
        => new(
            new ProcessKey(pid, 1000 + pid),
            name,
            imagePath,
            name,
            null,
            firstOnline,
            0,
            0,
            upRate,
            downRate,
            1,
            false,
            lowConfidence);

    private static MonitorSnapshot Snapshot(DateTimeOffset now, params ProcessSnapshot[] processes)
        => new()
        {
            Timestamp = now,
            Elapsed = TimeSpan.FromSeconds(1),
            UploadBytesPerSecond = 0,
            DownloadBytesPerSecond = 0,
            UploadBytesToday = 0,
            DownloadBytesToday = 0,
            ConnectionCount = 0,
            Adapters = Array.Empty<AdapterSnapshot>(),
            Processes = processes,
            ProcessLevelAvailable = true,
        };

    private sealed class FakeControlManager : IControlManager
    {
        public List<ControlRule> RulesForTest { get; } = new();

        public List<bool> EnforcementCalls { get; } = new();

        public bool Enforced { get; private set; }

        public bool IsAdministrator => true;

        public IReadOnlyList<ControlRule> Rules => RulesForTest;

        public bool IsEnforced(string appPath) => Enforced;

        public void Apply(ControlRule rule) => RulesForTest.Add(rule);

        public void Remove(string appPath) => RulesForTest.Clear();

        public void SetEnforcement(string appPath, bool enforced)
        {
            Enforced = enforced;
            EnforcementCalls.Add(enforced);
        }
    }
}
