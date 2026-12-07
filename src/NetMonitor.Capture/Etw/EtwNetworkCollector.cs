using System.Globalization;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;
using Microsoft.Extensions.Logging;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Accounting;
using NetMonitor.Core.Models;

namespace NetMonitor.Capture.Etw;

/// <summary>
/// 进程层（L2）采集器：消费 ETW <c>Microsoft-Windows-Kernel-Network</c> 实时事件，
/// 把每次 socket 发送/接收的字节数按 PID 累加进 <see cref="TrafficStore"/>。
/// <para>
/// <b>热路径纪律</b>（见设计文档 §5）：
/// 回调里只做"取字段 + 整数累加 + 入字典"，不做 IO、不打日志（异常路径才打且限流）、不分配大对象。
/// 下载满载时这里每秒可能被调用数万次。
/// </para>
/// </summary>
public sealed class EtwNetworkCollector : ICaptureHealth, IDisposable
{
    public const string SessionName = "NetMonitor-KernelNetwork";

    private const string KernelNetworkProvider = "Microsoft-Windows-Kernel-Network";
    private const string KernelProcessProvider = "Microsoft-Windows-Kernel-Process";

    /// <summary>Kernel-Process 的进程事件关键字。0x10 对应 WINEVENT_KEYWORD_PROCESS。</summary>
    private const ulong ProcessKeyword = 0x10;

    private readonly TrafficStore _store;
    private readonly ConnectionFlowLedger? _flowLedger;
    private readonly IProcessResolver _resolver;
    private readonly IProcessLifecycleSink _lifecycle;
    private readonly ILogger<EtwNetworkCollector> _logger;
    private readonly AddressCache _addressCache = new();
    private readonly object _stateGate = new();

    private TraceEventSession? _session;
    private Thread? _thread;
    private volatile bool _running;
    private volatile string? _degradedReason;

    private long _eventCount;
    private long _uploadBytes;
    private long _downloadBytes;
    private long _unmappedEvents;
    private long _consumeErrors;
    private int _unmappedSamplesLogged;
    private bool _disposed;

    public EtwNetworkCollector(
        TrafficStore store,
        IProcessResolver resolver,
        IProcessLifecycleSink lifecycle,
        ILogger<EtwNetworkCollector> logger,
        ConnectionFlowLedger? flowLedger = null)
    {
        _store = store;
        _flowLedger = flowLedger;
        _resolver = resolver;
        _lifecycle = lifecycle;
        _logger = logger;
    }

    /// <summary>已处理的事件总数（诊断用）。</summary>
    public long EventCount => Interlocked.Read(ref _eventCount);

    public long UploadBytesObserved => Interlocked.Read(ref _uploadBytes);

    public long DownloadBytesObserved => Interlocked.Read(ref _downloadBytes);

    /// <summary>没被识别成"PID + size + 方向"的事件数。非 0 说明映射表需要按实际 manifest 调整。</summary>
    public long UnmappedEvents => Interlocked.Read(ref _unmappedEvents);

    public bool IsRunning => _running;

    public bool ProcessLevelAvailable => _running && _degradedReason is null;

    public string? DegradedReason => _degradedReason;

    /// <summary>
    /// ETW 缓冲区溢出导致丢失的事件数。
    /// <para>
    /// 直接读 <c>ETWTraceEventSource.EventsLost</c>（运行时由 ETW 维护），而不是自己估算。
    /// 非 0 意味着"进程层统计偏低"，UI 必须显示告警——不允许静默丢数据。
    /// </para>
    /// </summary>
    public long DroppedEvents
    {
        get
        {
            try
            {
                return _session?.Source.EventsLost ?? _store.DroppedEvents;
            }
            catch (Exception)
            {
                // 会话正在销毁时读这个属性可能抛异常，退化为我们自己记的值
                return _store.DroppedEvents;
            }
        }
    }

    /// <summary>
    /// 启动实时会话。失败会抛出异常并把原因记入 <see cref="DegradedReason"/>。
    /// </summary>
    public void Start()
    {
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_running)
            {
                return;
            }

            try
            {
                var session = new TraceEventSession(SessionName, TraceEventSessionOptions.Create)
                {
                    StopOnDispose = true,

                    // 64 MB 缓冲：满速下载时事件突发很猛，缓冲小会直接丢事件。
                    BufferSizeMB = 64,
                };

                session.EnableProvider(KernelNetworkProvider, TraceEventLevel.Verbose, ulong.MaxValue);
                TryEnableProcessProvider(session);

                session.Source.Dynamic.All += OnEvent;

                _session = session;
                _thread = new Thread(ConsumeLoop)
                {
                    IsBackground = true,
                    Name = "NetMonitor.EtwConsumer",
                };

                _running = true;
                _thread.Start();

                _logger.LogInformation(
                    "ETW 采集已启动：会话 {Session}，Provider {Provider}",
                    SessionName,
                    KernelNetworkProvider);
            }
            catch (Exception ex)
            {
                _degradedReason = DescribeStartFailure(ex);
                _running = false;
                _logger.LogError(ex, "ETW 采集启动失败：{Reason}", _degradedReason);
                throw;
            }
        }
    }

    /// <summary>停止会话并回收线程。可重复调用。</summary>
    public void Stop()
    {
        lock (_stateGate)
        {
            TraceEventSession? session = _session;
            Thread? thread = _thread;
            _session = null;
            _thread = null;

            if (!_running && session is null)
            {
                return;
            }

            _running = false;

            try
            {
                // Dispose 会停止 ETW 会话，Source.Process() 随之返回。
                session?.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "停止 ETW 会话时出错");
            }

            if (thread is not null && thread != Thread.CurrentThread)
            {
                if (!thread.Join(TimeSpan.FromSeconds(3)))
                {
                    _logger.LogWarning("ETW 消费线程未在 3 秒内退出");
                }
            }

            _logger.LogInformation("ETW 采集已停止");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Stop();
        _disposed = true;
    }

    private void TryEnableProcessProvider(TraceEventSession session)
    {
        try
        {
            // 只订阅进程创建/退出（ID 1/2），用来即时失效 PID 缓存。
            session.EnableProvider(KernelProcessProvider, TraceEventLevel.Informational, ProcessKeyword);
        }
        catch (Exception ex)
        {
            // 拿不到不影响主功能：PID 复用还有 Revalidate 兜底，只是纠正会晚几秒。
            _logger.LogWarning(ex, "无法启用 {Provider}，PID 复用将依赖周期重校验", KernelProcessProvider);
        }
    }

    private void ConsumeLoop()
    {
        TraceEventSession? session = _session;
        if (session is null)
        {
            return;
        }

        try
        {
            // 阻塞直到会话停止
            session.Source.Process();
        }
        catch (Exception ex)
        {
            _degradedReason = "ETW 消费线程异常终止：" + ex.Message;
            _logger.LogError(ex, "ETW 消费线程异常");
        }
        finally
        {
            _running = false;
        }
    }

    private void OnEvent(TraceEvent data)
    {
        try
        {
            Interlocked.Increment(ref _eventCount);

            string? provider = data.ProviderName;

            if (string.Equals(provider, KernelNetworkProvider, StringComparison.OrdinalIgnoreCase))
            {
                HandleNetworkEvent(data);
            }
            else if (string.Equals(provider, KernelProcessProvider, StringComparison.OrdinalIgnoreCase))
            {
                HandleProcessEvent(data);
            }
        }
        catch (Exception ex)
        {
            // 限流：只记前 3 次，避免异常风暴把磁盘打满
            if (Interlocked.Increment(ref _consumeErrors) <= 3)
            {
                _logger.LogWarning(ex, "处理 ETW 事件失败（EventID={EventId}），已跳过", data.ID);
            }
        }
    }

    private void HandleNetworkEvent(TraceEvent data)
    {
        int eventId = (int)data.ID;

        if (!TryGetNumber(data, EtwEventMapping.PidFieldNames, out long pid) || pid <= 0)
        {
            CountUnmapped(data, "缺少可用 PID 字段");
            return;
        }

        if (!TryGetNumber(data, EtwEventMapping.SizeFieldNames, out long size) || size <= 0)
        {
            CountUnmapped(data, "缺少可用字节数字段");
            return;
        }

        TrafficDirection direction = EtwEventMapping.ResolveDirection(eventId, data.EventName);
        if (direction == TrafficDirection.None)
        {
            CountUnmapped(data, "无法判定发送/接收方向");
            return;
        }

        // 每次事件都查一次缓存（纯字典命中，约 20ns）。PID 复用由注册表的
        // 生命周期事件 + 周期重校验处理，这里不做系统调用。
        ProcessIdentity? identity = _resolver.Resolve((int)pid);
        ProcessKey key = identity?.Key ?? ProcessKey.FromPidOnly((int)pid);

        DateTimeOffset now = DateTimeOffset.UtcNow;

        if (direction == TrafficDirection.Upload)
        {
            _store.Add(key, size, 0L, now);
            Interlocked.Add(ref _uploadBytes, size);
        }
        else
        {
            _store.Add(key, 0L, size, now);
            Interlocked.Add(ref _downloadBytes, size);
        }

        AccumulateFlow(data, eventId, (int)pid, direction, size, now);
    }

    /// <summary>
    /// 把这条 ETW 事件归并到连接级账本。失败不会影响进程级统计——
    /// 连接级本来就只是估算，缺一条事件的后果远小于丢掉整个进程计数。
    /// </summary>
    private void AccumulateFlow(
        TraceEvent data,
        int eventId,
        int pid,
        TrafficDirection direction,
        long size,
        DateTimeOffset now)
    {
        if (_flowLedger is null)
        {
            return;
        }

        if (!EtwEventMapping.TryResolveFlowKind(eventId, data.EventName, out TransportProtocol protocol, out IpVersion version)
            || !TryGetNumber(data, EtwEventMapping.SourcePortNames, out long sourcePort)
            || !TryGetNumber(data, EtwEventMapping.DestinationPortNames, out long destinationPort)
            || sourcePort is < 0 or > ushort.MaxValue
            || destinationPort is < 0 or > ushort.MaxValue)
        {
            return;
        }

        string sourceAddress = _addressCache.Resolve(data, EtwEventMapping.SourceAddressNames, version);
        string destinationAddress = _addressCache.Resolve(data, EtwEventMapping.DestinationAddressNames, version);

        // 地址解析不出来时退化成空地址键，Snapshot 会用 (PID, 端口对) 做宽松匹配。
        bool localIsSource = direction == TrafficDirection.Upload;
        var key = new ConnectionFlowLedger.FlowKey(
            protocol,
            version,
            pid,
            (ushort)(localIsSource ? sourcePort : destinationPort),
            (ushort)(localIsSource ? destinationPort : sourcePort),
            localIsSource ? sourceAddress : destinationAddress,
            localIsSource ? destinationAddress : sourceAddress);

        _flowLedger.Add(
            key,
            direction == TrafficDirection.Upload ? size : 0L,
            direction == TrafficDirection.Download ? size : 0L,
            now);
    }

    private void HandleProcessEvent(TraceEvent data)
    {
        int eventId = (int)data.ID;

        // Kernel-Process: 1 = ProcessStart, 2 = ProcessStop
        if (eventId != 1 && eventId != 2)
        {
            return;
        }

        if (!TryGetNumber(data, EtwEventMapping.PidFieldNames, out long pid) || pid <= 0)
        {
            return;
        }

        if (eventId == 1)
        {
            _lifecycle.OnProcessStarted((int)pid);
        }
        else
        {
            _lifecycle.OnProcessStopped((int)pid);
        }
    }

    /// <summary>
    /// 从 payload 里按名称取数字。payload 的名称和顺序由 manifest 决定，
    /// 不同 Windows 版本可能不同，所以按"候选名 + 忽略大小写"匹配，而不是按位置取。
    /// </summary>
    private static bool TryGetNumber(TraceEvent data, string[] candidateNames, out long value)
    {
        value = 0L;

        string[]? names = data.PayloadNames;
        if (names is null || names.Length == 0)
        {
            return false;
        }

        foreach (string candidate in candidateNames)
        {
            for (int i = 0; i < names.Length; i++)
            {
                if (!string.Equals(names[i], candidate, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                object? raw = data.PayloadValue(i);
                if (raw is null)
                {
                    return false;
                }

                try
                {
                    value = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        return false;
    }

    private void CountUnmapped(TraceEvent data, string reason)
    {
        Interlocked.Increment(ref _unmappedEvents);

        // 只打印前几个样本，既是诊断线索又不至于刷屏
        if (Interlocked.Increment(ref _unmappedSamplesLogged) <= 5)
        {
            string payload = data.PayloadNames is { Length: > 0 } names
                ? string.Join(", ", names)
                : "(空)";

            _logger.LogWarning(
                "无法解析的 ETW 事件：EventID={EventId} Name={Name} 原因={Reason} 字段=[{Payload}]",
                data.ID,
                data.EventName,
                reason,
                payload);
        }
    }

    private static string DescribeStartFailure(Exception ex)
    {
        if (ex is UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return "ETW 实时会话需要管理员权限，请以管理员身份运行 NetMonitor";
        }

        return "ETW 采集启动失败：" + ex.Message;
    }
}
