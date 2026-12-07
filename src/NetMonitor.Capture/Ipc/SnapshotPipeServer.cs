using System.IO.Pipes;
using System.Text;
using NetMonitor.Core.Models;

namespace NetMonitor.Capture.Ipc;

/// <summary>
/// 服务端的命名管道广播器。每条快照序列化为一行 JSON，
/// 客户端（<see cref="PipeSnapshotSource"/>）按行读取。
/// </summary>
public sealed class SnapshotPipeServer : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly object _gate = new();
    private readonly List<NamedPipeServerStream> _clients = new();
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private bool _disposed;

    public SnapshotPipeServer(string pipeName = PipeSnapshotSource.DefaultPipeName)
    {
        _pipeName = pipeName;
    }

    public int ClientCount
    {
        get
        {
            lock (_gate)
            {
                return _clients.Count;
            }
        }
    }

    public void Start(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_acceptLoop is not null)
        {
            return;
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken token = _cts.Token;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(token), CancellationToken.None);
    }

    /// <summary>把快照发给所有已连接客户端。断线的客户端会被移除，不影响其他客户端。</summary>
    public async Task BroadcastAsync(MonitorSnapshot snapshot, CancellationToken token = default)
    {
        byte[] payload;
        try
        {
            payload = Encoding.UTF8.GetBytes(SnapshotWire.Serialize(snapshot) + "\n");
        }
        catch (Exception)
        {
            // 序列化失败不能拖垮监控循环
            return;
        }

        NamedPipeServerStream[] clients;
        lock (_gate)
        {
            clients = _clients.ToArray();
        }

        List<NamedPipeServerStream>? dead = null;
        foreach (NamedPipeServerStream client in clients)
        {
            try
            {
                await client.WriteAsync(payload, token).ConfigureAwait(false);
                await client.FlushAsync(token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                (dead ??= new List<NamedPipeServerStream>()).Add(client);
            }
        }

        if (dead is null)
        {
            return;
        }

        lock (_gate)
        {
            foreach (NamedPipeServerStream client in dead)
            {
                _clients.Remove(client);
                client.Dispose();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }

        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 正常退出
            }
        }

        _cts?.Dispose();

        lock (_gate)
        {
            foreach (NamedPipeServerStream client in _clients)
            {
                client.Dispose();
            }

            _clients.Clear();
        }
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var server = new NamedPipeServerStream(
                _pipeName,
                PipeDirection.Out,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);

            try
            {
                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                lock (_gate)
                {
                    _clients.Add(server);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                server.Dispose();
                break;
            }
            catch (Exception)
            {
                server.Dispose();
                await Task.Delay(500, token).ConfigureAwait(false);
            }
        }
    }
}
