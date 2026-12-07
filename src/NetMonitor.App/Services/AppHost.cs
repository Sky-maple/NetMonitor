using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetMonitor.App.ViewModels;
using NetMonitor.Capture.Etw;
using NetMonitor.Capture.Firewall;
using NetMonitor.Capture.Ipc;
using NetMonitor.Capture.IpHelper;
using NetMonitor.Capture.Processes;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Accounting;
using NetMonitor.Core.Alerting;
using NetMonitor.Core.Monitoring;
using NetMonitor.Core.Options;

using NetMonitor.Storage;

namespace NetMonitor.App.Services;

/// <summary>
/// 组合根（composition root）。
/// <para>
/// 只在这里把接口和实现绑在一起，其他任何地方都不许 new 采集器——
/// 这样第四阶段把采集搬进 Windows Service 时，改动只发生在这一处。
/// </para>
/// </summary>
public static class AppHost
{
    public static ServiceProvider Build(MonitorOptions options, ILoggerFactory loggerFactory)
    {
        var services = new ServiceCollection();

        services.AddSingleton(options);
        services.AddSingleton(loggerFactory);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));

        services.AddSingleton<IClock, SystemClock>();

        // 进程级流量累加器：ETW 采集器写、监控循环读，必须是同一个实例
        services.AddSingleton<TrafficStore>();

        // 连接级估算账本：同样由 ETW 写、监控循环读，必须共享单例
        services.AddSingleton<ConnectionFlowLedger>();

        // 历史仓储：写入端给采集循环，读取端给历史页，必须指向同一个数据库
        services.AddSingleton(sp => new SqliteHistoryStore(
            Path.Combine(AppPaths.DataDirectory, "netmonitor.db"),
            sp.GetRequiredService<ILogger<SqliteHistoryStore>>(),
            options.RetentionDays));
        services.AddSingleton<IHistorySink>(sp => sp.GetRequiredService<SqliteHistoryStore>());
        services.AddSingleton<IHistoryReader>(sp => sp.GetRequiredService<SqliteHistoryStore>());

        // 联网控制：规则存同一个库，执行端是真实的 Windows Firewall
        services.AddSingleton(sp => new SqliteControlStore(
            Path.Combine(AppPaths.DataDirectory, "netmonitor.db"),
            sp.GetRequiredService<ILogger<SqliteControlStore>>()));
        services.AddSingleton<IControlRuleStore>(sp => sp.GetRequiredService<SqliteControlStore>());
        services.AddSingleton<IControlManager, FirewallControlManager>();

        // 告警规则 + 限速器
        services.AddSingleton<AlertOptions>();
        services.AddSingleton<AlertService>();
        services.AddSingleton<ThrottleController>();

        services.AddSingleton<IConfirmationService, ConfirmationService>();
        services.AddSingleton<IStartupService, StartupTaskService>();

        // 进程身份解析器同时承担生命周期接收端，两条接口指向同一个单例
        services.AddSingleton<ProcessRegistry>();
        services.AddSingleton<IProcessResolver>(sp => sp.GetRequiredService<ProcessRegistry>());
        services.AddSingleton<IProcessLifecycleSink>(sp => sp.GetRequiredService<ProcessRegistry>());

        services.AddSingleton<IAdapterCounterReader, AdapterCounterReader>();
        services.AddSingleton<IConnectionReader, IpHelperConnectionReader>();
        services.AddSingleton<IProcessScanner, SystemProcessScanner>();

        services.AddSingleton<EtwNetworkCollector>();
        services.AddSingleton<ICaptureHealth>(sp => sp.GetRequiredService<EtwNetworkCollector>());

        if (options.UseBackgroundService)
        {
            // 服务模式：UI 不跑 ETW，只连命名管道读服务广播的快照。
            services.AddSingleton<PipeSnapshotSource>();
            services.AddSingleton<ISnapshotSource>(sp => sp.GetRequiredService<PipeSnapshotSource>());
        }
        else
        {
            services.AddSingleton<MonitorCoordinator>();
            services.AddSingleton<ISnapshotSource>(sp => sp.GetRequiredService<MonitorCoordinator>());
        }

        services.AddSingleton<IconCache>();

        services.AddSingleton<DashboardViewModel>();
        services.AddSingleton<ProcessesViewModel>();
        services.AddSingleton<ConnectionsViewModel>();
        services.AddSingleton<HistoryViewModel>();
        services.AddSingleton<NetworkControlViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<ShellViewModel>();

        // ValidateOnBuild：启动时就把依赖图检查一遍，别等某个页面点开才炸
        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        });
    }
}
