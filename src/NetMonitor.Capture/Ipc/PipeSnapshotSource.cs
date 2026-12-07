using System.IO.Pipes;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Models;

namespace NetMonitor.Capture.Ipc;

/// <summary>
/// 命名管道快照来源。服务模式下 UI 不自己跑 ETW，而是订阅后台服务的快照流。
/// <para>
/// 与进程内模式共用 <see cref="ISnapshotSource"/> 契约，因此所有 ViewModel 不需要改动。
/// </para>
/// </summary>
public sealed class PipeSnapshotSource : ISnapshotSource
{
    public const string DefaultPipeName = "netmonitor-snapshots";

    private readonly string _pipeName;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private bool _disposed;

    public PipeSnapshotSource(string pipeName = DefaultPipeName)
    {
        _pipeName = pipeName;
    }

    public event EventHandler<MonitorSnapshot>? SnapshotReady;

    public MonitorSnapshot? Latest { get; private set; }

    public bool IsConnected { get; private set; }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_loop is not null)
        {
            return Task.CompletedTask;
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken token = _cts.Token;
        _loop = Task.Run(() => RunAsync(token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts = _cts;
        Task? loop = _loop;
        _cts = null;
        _loop = null;

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 正常退出
            }
        }

        cts?.Dispose();
        IsConnected = false;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAsync().ConfigureAwait(false);
    }

    private async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await using var client = new NamedPipeClientStream(
                    ".",
                    _pipeName,
                    PipeDirection.In,
                    PipeOptions.Asynchronous);

                await client.ConnectAsync(1500, token).ConfigureAwait(false);
                IsConnected = true;

                using var reader = new StreamReader(client);
                while (!token.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                    if (line is null)
                    {
                        break;
                    }

                    MonitorSnapshot? snapshot = SnapshotWire.Deserialize(line);
                    if (snapshot is null)
                    {
                        continue;
                    }

                    Latest = snapshot;
                    SnapshotReady?.Invoke(this, snapshot);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                // 服务还没起来或正在重启：静默重试，但通过 IsConnected 让 UI 能提示降级。
            }
            finally
            {
                IsConnected = false;
            }

            if (!token.IsCancellationRequested)
            {
                await Task.Delay(1000, token).ConfigureAwait(false);
            }
        }
    }
}
