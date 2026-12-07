using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NetMonitor.Capture.Etw;
using NetMonitor.Capture.Ipc;
using NetMonitor.Capture.IpHelper;
using NetMonitor.Capture.Processes;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Accounting;
using NetMonitor.Core.Alerting;
using NetMonitor.Core.Monitoring;
using NetMonitor.Core.Options;
using NetMonitor.Storage;

namespace NetMonitor.Service;

public static class Program
{
    public static void Main(string[] args)
        => CreateHostBuilder(args).Build().Run();

    private static IHostBuilder CreateHostBuilder(string[] args)
        => Host.CreateDefaultBuilder(args)
            .UseWindowsService(options => options.ServiceName = "NetMonitor")
            .ConfigureServices((context, services) =>
            {
                var options = new MonitorOptions();
                services.AddSingleton(options);
                services.AddSingleton<AlertOptions>();
                services.AddSingleton<IClock, SystemClock>();

                services.AddSingleton<TrafficStore>();
                services.AddSingleton<ConnectionFlowLedger>();

                string dataDirectory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "NetMonitor",
                    "data");
                Directory.CreateDirectory(dataDirectory);

                services.AddSingleton(_ => new SqliteHistoryStore(
                    Path.Combine(dataDirectory, "netmonitor.db"),
                    _.GetRequiredService<ILogger<SqliteHistoryStore>>(),
                    options.RetentionDays));
                services.AddSingleton<IHistorySink>(sp => sp.GetRequiredService<SqliteHistoryStore>());
                services.AddSingleton<IHistoryReader>(sp => sp.GetRequiredService<SqliteHistoryStore>());

                services.AddSingleton<ProcessRegistry>();
                services.AddSingleton<IProcessResolver>(sp => sp.GetRequiredService<ProcessRegistry>());
                services.AddSingleton<IProcessLifecycleSink>(sp => sp.GetRequiredService<ProcessRegistry>());

                services.AddSingleton<IAdapterCounterReader, AdapterCounterReader>();
                services.AddSingleton<IConnectionReader, IpHelperConnectionReader>();
                services.AddSingleton<IProcessScanner, SystemProcessScanner>();

                services.AddSingleton<EtwNetworkCollector>();
                services.AddSingleton<ICaptureHealth>(sp => sp.GetRequiredService<EtwNetworkCollector>());

                services.AddSingleton<MonitorCoordinator>();
                services.AddSingleton<ISnapshotSource>(sp => sp.GetRequiredService<MonitorCoordinator>());

                services.AddSingleton<AlertService>();
                services.AddSingleton<SnapshotPipeServer>();
                services.AddHostedService<MonitorWorker>();
            });
}
