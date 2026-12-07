using Microsoft.Extensions.Logging;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Accounting;
using NetMonitor.Core.Models;
using NetMonitor.Core.Options;

namespace NetMonitor.Core.Monitoring;

/// <summary>
/// 监控主循环：每秒把三层数据源采一遍，算出速率，产出一份不可变快照。
/// <para>
/// 职责边界很明确——它<b>只做聚合与换算</b>，不碰任何 P/Invoke、不碰 ETW、不碰 UI。
/// 采集细节在 <see cref="IAdapterCounterReader"/> / <see cref="IConnectionReader"/> / <see cref="IProcessScanner"/>
/// 后面，所以这个类可以完全用假数据源做单元测试。
/// </para>
/// </summary>
public sealed class MonitorCoordinator : ISnapshotSource
{
    /// <summary>每轮刷新最多解析多少个新路径的版本信息（磁盘 IO 节流）。</summary>
    private const int MaxDescriptionPerTick = 12;

    private readonly IAdapterCounterReader _adapterReader;
    private readonly IConnectionReader _connectionReader;
    private readonly IProcessScanner _processScanner;
    private readonly IProcessResolver _resolver;
    private readonly TrafficStore _store;
    private readonly ConnectionFlowLedger? _flowLedger;
    private readonly IHistorySink? _history;
    private readonly MonitorOptions _options;
    private readonly ILogger<MonitorCoordinator> _logger;
    private readonly ICaptureHealth? _health;
    private readonly IClock _clock;

    private readonly Dictionary<ulong, CounterDeltaMeter> _adapterInMeters = new();
    private readonly Dictionary<ulong, CounterDeltaMeter> _adapterOutMeters = new();
    private readonly Dictionary<ProcessKey, CounterDeltaMeter> _processUpMeters = new();
    private readonly Dictionary<ProcessKey, CounterDeltaMeter> _processDownMeters = new();

    // 已退出进程的身份缓存：进程退出后仍然能在列表里显示名字，直到被清理。
    private readonly Dictionary<ProcessKey, ProcessIdentity> _identityCache = new();

    // 已经请求过"软件名称"的路径，避免每轮重复排队
    private readonly HashSet<string> _descriptionRequested = new(StringComparer.OrdinalIgnoreCase);
    private int _descriptionBudget;

    private IReadOnlyList<ConnectionInfo> _connections = Array.Empty<ConnectionInfo>();
    private IReadOnlyList<int> _livePids = Array.Empty<int>();
    private HashSet<ProcessKey> _liveKeys = new();

    private DateTimeOffset _lastTick;
    private DateTimeOffset _lastConnectionSample = DateTimeOffset.MinValue;
    private DateTimeOffset _lastProcessScan = DateTimeOffset.MinValue;
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;

    private DateOnly _todayDate;
    private long _uploadToday;
    private long _downloadToday;

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private bool _disposed;

    public MonitorCoordinator(
        IAdapterCounterReader adapterReader,
        IConnectionReader connectionReader,
        IProcessScanner processScanner,
        IProcessResolver resolver,
        TrafficStore store,
        MonitorOptions options,
        ILogger<MonitorCoordinator> logger,
        ICaptureHealth? health = null,
        IClock? clock = null,
        ConnectionFlowLedger? flowLedger = null,
        IHistorySink? history = null)
    {
        _adapterReader = adapterReader;
        _connectionReader = connectionReader;
        _processScanner = processScanner;
        _resolver = resolver;
        _store = store;
        _flowLedger = flowLedger;
        _history = history;
        _options = options;
        _logger = logger;
        _health = health;
        _clock = clock ?? new SystemClock();
    }

    public event EventHandler<MonitorSnapshot>? SnapshotReady;

    public MonitorSnapshot? Latest { get; private set; }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_loop is not null)
        {
            return Task.CompletedTask;
        }

        // 记录起点，保证第一轮的 elapsed 是真实的 1 秒而不是"从 0001 年到现在"。
        _lastTick = _clock.UtcNow;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken token = _cts.Token;
        _loop = Task.Run(() => RunAsync(token), CancellationToken.None);
        _logger.LogInformation("监控循环已启动，刷新间隔 {Interval}", _options.TickInterval);
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        if (_cts is null)
        {
            return;
        }

        await _cts.CancelAsync().ConfigureAwait(false);

        Task? loop = _loop;
        _loop = null;

        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 正常停止路径，无需记录
            }
        }

        _cts.Dispose();
        _cts = null;

        // 退出前把内存里还没到写入周期的增量落盘，否则最后一分钟数据会丢。
        try
        {
            _history?.Flush();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "退出时刷新历史数据失败");
        }

        _logger.LogInformation("监控循环已停止");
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

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_options.TickInterval);

        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    Tick();
                }
                catch (Exception ex)
                {
                    // 单轮失败不能杀死监控循环：记日志，下一轮继续。
                    _logger.LogError(ex, "本轮监控刷新失败，已跳过并继续下一轮");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常退出
        }
    }

    /// <summary>
    /// 执行一轮采样。internal 是为了让单元测试可以注入假时钟/假数据源逐轮驱动，
    /// 不必等待真实定时器（否则测试会既慢又不稳定）。
    /// </summary>
    internal void Tick()
    {
        DateTimeOffset now = _clock.UtcNow;
        TimeSpan elapsed = now - _lastTick;

        // 时钟回拨或首次调用都可能得到非法间隔，用一个安全值兜底，避免速率为 Infinity。
        if (elapsed <= TimeSpan.Zero || elapsed > _options.TickInterval + TimeSpan.FromSeconds(30))
        {
            elapsed = _options.TickInterval;
        }

        _lastTick = now;

        if (now - _lastConnectionSample >= _options.ConnectionSampleInterval)
        {
            try
            {
                _connections = _connectionReader.Read();
                _lastConnectionSample = now;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "连接表采样失败，沿用上一次结果");
            }
        }

        if (now - _lastProcessScan >= _options.ProcessScanInterval)
        {
            try
            {
                _livePids = _processScanner.EnumeratePids();
                _lastProcessScan = now;

                // PID 复用的兜底防线：把缓存和真实进程表对齐。
                // 推送式的进程退出事件可能缺席（权限/事件丢失），所以必须有这一步。
                _resolver.Revalidate(_livePids);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "进程枚举或身份重校验失败，沿用上一次结果");
            }
        }

        // 每个 tick 只允许为少量新路径读版本信息：把一次性的磁盘 IO 摊到多秒，
        // 避免第一轮刷新因为几百个进程而卡住几秒。
        _descriptionBudget = MaxDescriptionPerTick;

        AdapterSampleResult adapterSample = SampleAdapters(elapsed);
        AccumulateToday(adapterSample.UpDelta, adapterSample.DownDelta, now);

        Dictionary<int, int> connectionCounts = BuildConnectionCounts(_connections);
        ProcessTrafficTick[] traffic = _store.Snapshot();
        List<ProcessSnapshot> processes = BuildProcessRows(elapsed, connectionCounts, traffic);

        // 历史落库：只把本轮增量交给仓储，每秒写盘的活儿由它自己攒到一分钟一次。
        try
        {
            _history?.Record(now, traffic, processes, adapterSample.HourDeltas);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "历史增量入队失败，本轮数据可能缺失");
        }

        // 连接级视图：五元组来自 L3 快照，字节数来自 ETW 五元组账本的估算。
        // 没启用账本时给空列表——绝不能假装字节数为 0 是"真实没有流量"。
        IReadOnlyList<ConnectionSnapshot> connections = _flowLedger?.Snapshot(
            _connections,
            pid => _resolver.Resolve(pid),
            now) ?? Array.Empty<ConnectionSnapshot>();

        MaybePrune(now);

        var snapshot = new MonitorSnapshot
        {
            Timestamp = now,
            Elapsed = elapsed,
            UploadBytesPerSecond = adapterSample.UpRate,
            DownloadBytesPerSecond = adapterSample.DownRate,
            UploadBytesToday = _uploadToday,
            DownloadBytesToday = _downloadToday,
            ConnectionCount = _connections.Count,
            Connections = connections,
            ActiveAdapterName = adapterSample.ActiveAdapterName,
            Adapters = adapterSample.Adapters,
            Processes = processes,
            ProcessLevelAvailable = _health?.ProcessLevelAvailable ?? true,
            DegradedReason = _health?.DegradedReason,
            DroppedEvents = _health?.DroppedEvents ?? _store.DroppedEvents,
        };

        Latest = snapshot;
        SnapshotReady?.Invoke(this, snapshot);
    }

    private AdapterSampleResult SampleAdapters(TimeSpan elapsed)
    {
        IReadOnlyList<AdapterCounterSample> samples;

        try
        {
            samples = _adapterReader.Read();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "网卡计数器读取失败");
            samples = Array.Empty<AdapterCounterSample>();
        }

        var list = new List<AdapterSnapshot>(samples.Count);
        var hourDeltas = new List<AdapterHourSample>(samples.Count);
        double totalUpRate = 0d;
        double totalDownRate = 0d;
        long totalUpDelta = 0L;
        long totalDownDelta = 0L;
        string? activeName = null;
        double bestScore = -1d;

        foreach (AdapterCounterSample sample in samples)
        {
            // 过滤层接口（WFP/LWF/Npcap/QoS…）的计数器与底层物理网卡完全相同，
            // 直接跳过，否则每一层都会重复计入一次流量。
            if (sample.IsFilterInterface)
            {
                continue;
            }

            if (!_adapterOutMeters.TryGetValue(sample.Luid, out CounterDeltaMeter? outMeter))
            {
                outMeter = new CounterDeltaMeter();
                _adapterOutMeters[sample.Luid] = outMeter;
            }

            if (!_adapterInMeters.TryGetValue(sample.Luid, out CounterDeltaMeter? inMeter))
            {
                inMeter = new CounterDeltaMeter();
                _adapterInMeters[sample.Luid] = inMeter;
            }

            // OutOctets = 本机发出的字节 = 上传；InOctets = 收到的字节 = 下载。
            long upDelta = outMeter.Observe((long)sample.OutOctets);
            long downDelta = inMeter.Observe((long)sample.InOctets);

            bool included = IsAdapterIncluded(sample);
            double upRate = included ? CounterDeltaMeter.ToRate(upDelta, elapsed) : 0d;
            double downRate = included ? CounterDeltaMeter.ToRate(downDelta, elapsed) : 0d;

            if (included)
            {
                totalUpRate += upRate;
                totalDownRate += downRate;
                totalUpDelta += upDelta;
                totalDownDelta += downDelta;

                // 历史库只记"计入 L1 总量"的网卡，口径与首页一致。
                hourDeltas.Add(new AdapterHourSample(sample.Luid, sample.Name, upDelta, downDelta));

                double score = upRate + downRate;
                if (score > bestScore)
                {
                    bestScore = score;
                    activeName = sample.Name;
                }
            }

            list.Add(new AdapterSnapshot(
                sample.Luid,
                sample.Index,
                sample.Name,
                sample.Description,
                sample.IfType,
                sample.IsUp,
                sample.LinkSpeed,
                upRate,
                downRate,
                included));
        }

        // 本轮完全无流量时，退化为"链路速率最高的启用网卡"，避免首页出现空值。
        if (activeName is null)
        {
            AdapterSnapshot? fallback = list
                .Where(a => a.IsIncluded && a.IsUp)
                .OrderByDescending(a => a.LinkSpeed)
                .FirstOrDefault();

            activeName = fallback?.Name;
        }

        return new AdapterSampleResult(
            totalUpRate,
            totalDownRate,
            totalUpDelta,
            totalDownDelta,
            list,
            activeName,
            hourDeltas);
    }

    private bool IsAdapterIncluded(AdapterCounterSample sample)
    {
        // 口径判断集中在 AdapterPolicy，诊断工具用的是同一套规则，避免两处不一致
        return !AdapterPolicy.Evaluate(sample, _options.IncludeVirtualAdapters, _options.PinnedAdapterName).IsExcluded;
    }

    private void AccumulateToday(long upDelta, long downDelta, DateTimeOffset now)
    {
        DateOnly localDate = DateOnly.FromDateTime(now.ToLocalTime().DateTime);

        if (_todayDate != default && localDate != _todayDate)
        {
            _uploadToday = 0;
            _downloadToday = 0;
        }

        _todayDate = localDate;

        if (upDelta > 0)
        {
            _uploadToday += upDelta;
        }

        if (downDelta > 0)
        {
            _downloadToday += downDelta;
        }
    }

    private static Dictionary<int, int> BuildConnectionCounts(IReadOnlyList<ConnectionInfo> connections)
    {
        var counts = new Dictionary<int, int>(Math.Max(16, connections.Count / 2));

        foreach (ConnectionInfo connection in connections)
        {
            counts.TryGetValue(connection.OwningPid, out int current);
            counts[connection.OwningPid] = current + 1;
        }

        return counts;
    }

    private List<ProcessSnapshot> BuildProcessRows(
        TimeSpan elapsed,
        IReadOnlyDictionary<int, int> connectionCounts,
        ProcessTrafficTick[] traffic)
    {
        var rows = new List<ProcessSnapshot>(traffic.Length + _livePids.Count);
        var seenKeys = new HashSet<ProcessKey>(traffic.Length + _livePids.Count);
        var liveKeys = new HashSet<ProcessKey>(traffic.Length + _livePids.Count);

        // 先处理"有流量记录"的进程（含已退出但仍有累计值的）。
        foreach (ProcessTrafficTick tick in traffic)
        {
            seenKeys.Add(tick.Key);
            liveKeys.Add(tick.Key);
            rows.Add(BuildRow(tick.Key, tick, elapsed, connectionCounts, null));
        }

        // 再补齐"活着但当前没有任何网络活动"的进程，这样"过滤无流量进程"开关才有意义。
        foreach (int pid in _livePids)
        {
            ProcessIdentity? identity = _resolver.Resolve(pid);
            if (identity is null)
            {
                continue;
            }

            if (!seenKeys.Add(identity.Key))
            {
                continue;
            }

            liveKeys.Add(identity.Key);
            var empty = new ProcessTrafficTick(identity.Key, 0L, 0L, default);
            rows.Add(BuildRow(identity.Key, empty, elapsed, connectionCounts, identity));
        }

        _liveKeys = liveKeys;
        return rows;
    }

    private ProcessSnapshot BuildRow(
        in ProcessKey key,
        in ProcessTrafficTick tick,
        TimeSpan elapsed,
        IReadOnlyDictionary<int, int> connectionCounts,
        ProcessIdentity? knownIdentity)
    {
        ProcessIdentity? identity = knownIdentity
            ?? _resolver.Resolve(key)
            ?? (_identityCache.TryGetValue(key, out ProcessIdentity? cached) ? cached : null);

        if (identity is not null)
        {
            _identityCache[key] = identity;
        }
        else
        {
            identity = new ProcessIdentity(
                key,
                key.Pid <= 4 ? "System" : $"PID {key.Pid}",
                null,
                null,
                null,
                key.Pid <= 4,
                true);
        }

        if (!_processUpMeters.TryGetValue(key, out CounterDeltaMeter? upMeter))
        {
            upMeter = new CounterDeltaMeter();
            _processUpMeters[key] = upMeter;
        }

        if (!_processDownMeters.TryGetValue(key, out CounterDeltaMeter? downMeter))
        {
            downMeter = new CounterDeltaMeter();
            _processDownMeters[key] = downMeter;
        }

        long upDelta = upMeter.Observe(tick.UploadBytes);
        long downDelta = downMeter.Observe(tick.DownloadBytes);

        connectionCounts.TryGetValue(key.Pid, out int connectionCount);

        string? description = identity.Description ?? ResolveDescription(identity.ImagePath);

        return new ProcessSnapshot(
            key,
            identity.Name,
            identity.ImagePath,
            description,
            identity.StartTime,
            tick.FirstOnlineAt == default ? null : tick.FirstOnlineAt,
            tick.UploadBytes,
            tick.DownloadBytes,
            CounterDeltaMeter.ToRate(upDelta, elapsed),
            CounterDeltaMeter.ToRate(downDelta, elapsed),
            connectionCount,
            identity.IsSystem,
            identity.LowConfidence || key.IsLowConfidence);
    }

    /// <summary>
    /// 取"软件名称"（exe 的文件描述）。每个 tick 有次数上限，未解析到的下一轮继续，
    /// 这样既不会阻塞刷新，也不会在同一次刷新里做几十次磁盘读取。
    /// </summary>
    private string? ResolveDescription(string? imagePath)
    {
        if (string.IsNullOrEmpty(imagePath))
        {
            return null;
        }

        if (_descriptionRequested.Contains(imagePath))
        {
            return _resolver.GetDescription(imagePath);
        }

        if (_descriptionBudget <= 0)
        {
            return null;
        }

        _descriptionBudget--;
        _descriptionRequested.Add(imagePath);
        return _resolver.GetDescription(imagePath);
    }

    private void MaybePrune(DateTimeOffset now)
    {
        if (now - _lastPrune < _options.PruneInterval)
        {
            return;
        }

        _lastPrune = now;

        try
        {
            // 连接级账本只保留最近 5 分钟见过的流，防止被历史连接占满容量。
            _flowLedger?.Prune(now, TimeSpan.FromMinutes(5));

            // 保留仍然活着的进程实例；Resolve 失败说明进程已退出。
            _store.Prune(k => _liveKeys.Contains(k) || _resolver.Resolve(k) is not null);

            var dead = new List<ProcessKey>();
            foreach (ProcessKey key in _processUpMeters.Keys)
            {
                if (!_liveKeys.Contains(key) && _resolver.Resolve(key) is null)
                {
                    dead.Add(key);
                }
            }

            foreach (ProcessKey key in dead)
            {
                _processUpMeters.Remove(key);
                _processDownMeters.Remove(key);
                _identityCache.Remove(key);
            }

            if (dead.Count > 0)
            {
                _logger.LogDebug("清理了 {Count} 个已退出进程的缓存条目", dead.Count);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "清理已退出进程缓存失败");
        }
    }

    private readonly record struct AdapterSampleResult(
        double UpRate,
        double DownRate,
        long UpDelta,
        long DownDelta,
        List<AdapterSnapshot> Adapters,
        string? ActiveAdapterName,
        IReadOnlyList<AdapterHourSample> HourDeltas);
}
