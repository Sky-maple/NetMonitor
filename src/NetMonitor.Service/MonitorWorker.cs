using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NetMonitor.Capture.Etw;
using NetMonitor.Capture.Ipc;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Alerting;
using NetMonitor.Core.Monitoring;
using NetMonitor.Storage;

namespace NetMonitor.Service;

/// <summary>
/// 服务形态的生命周期：ETW → 监控循环 → 历史落库 → 命名管道广播。
/// UI 进程可以完全不跑采集，只作为管道的客户端。
/// </summary>
public sealed class MonitorWorker : BackgroundService
{
    private readonly EtwNetworkCollector _collector;
    private readonly MonitorCoordinator _coordinator;
    private readonly SqliteHistoryStore _history;
    private readonly SnapshotPipeServer _pipe;
    private readonly AlertService _alerts;
    private readonly ILogger<MonitorWorker> _logger;

    public MonitorWorker(
        EtwNetworkCollector collector,
        MonitorCoordinator coordinator,
        SqliteHistoryStore history,
        SnapshotPipeServer pipe,
        AlertService alerts,
        ILogger<MonitorWorker> logger)
    {
        _collector = collector;
        _coordinator = coordinator;
        _history = history;
        _pipe = pipe;
        _alerts = alerts;
        _logger = logger;
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        _history.Start();

        try
        {
            _collector.Start();
        }
        catch (Exception ex)
        {
            // 服务继续跑：至少网卡层数据还能通过管道给 UI
            _logger.LogError(ex, "ETW 启动失败，服务进入仅网卡层降级模式");
        }

        _pipe.Start(cancellationToken);
        _coordinator.SnapshotReady += OnSnapshotReady;

        await _coordinator.StartAsync(cancellationToken).ConfigureAwait(false);
        await base.StartAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("NetMonitor 服务已启动，正在广播命名管道 {Pipe}", PipeSnapshotSource.DefaultPipeName);
    }

    private void OnSnapshotReady(object? sender, Core.Models.MonitorSnapshot snapshot)
    {
        _alerts.Evaluate(snapshot);

        // 广播不能阻塞采集线程；写失败由 SnapshotPipeServer 内部清理断线客户端。
        _ = _pipe.BroadcastAsync(snapshot);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _coordinator.SnapshotReady -= OnSnapshotReady;
        await _coordinator.StopAsync().ConfigureAwait(false);
        _collector.Dispose();
        await _history.StopAsync().ConfigureAwait(false);
        await _pipe.DisposeAsync().ConfigureAwait(false);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("NetMonitor 服务已停止");
    }
}
