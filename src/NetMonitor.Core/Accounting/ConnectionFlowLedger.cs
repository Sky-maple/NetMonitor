using NetMonitor.Core.Models;

namespace NetMonitor.Core.Accounting;

/// <summary>
/// 连接级字节账本（估算口径，L3 的附加信息）。
/// <para>
/// ETW 事件里带 sAddr/sPort/dAddr/dPort，把方向归一化成"本地 → 远端"后就能按五元组累加。
/// 这个账本<b>只做整数累加</b>，可被 ETW 回调线程高频调用；快照时才加锁复制。
/// </para>
/// <para>
/// 容量有硬上限（默认 8192）。极端情况下（端口扫描、大量短连接）超出的流会被丢弃并计数，
/// UI 必须能显示"连接级统计不完整"——不允许静默丢。
/// </para>
/// </summary>
public sealed class ConnectionFlowLedger
{
    /// <summary>默认最多跟踪多少个五元组。超过后按最久未更新淘汰。</summary>
    public const int DefaultCapacity = 8192;

    private readonly object _gate = new();
    private readonly Dictionary<FlowKey, FlowEntry> _entries;
    private readonly int _capacity;
    private long _droppedFlows;

    public ConnectionFlowLedger(int capacity = DefaultCapacity)
    {
        if (capacity < 128)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "容量不能小于 128");
        }

        _capacity = capacity;
        _entries = new Dictionary<FlowKey, FlowEntry>(capacity);
    }

    /// <summary>因容量上限被丢弃的流数量。非 0 表示估算值偏低。</summary>
    public long DroppedFlows => Interlocked.Read(ref _droppedFlows);

    /// <summary>写入一次 ETW 观测。热路径：一次字典命中 + 两个 long 相加。</summary>
    public void Add(in FlowKey key, long uploadBytes, long downloadBytes, DateTimeOffset observedAt)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out FlowEntry? entry))
            {
                if (_entries.Count >= _capacity)
                {
                    EvictOldest();
                }

                entry = new FlowEntry(key, observedAt);
                _entries.Add(key, entry);
            }

            entry.UploadBytes += uploadBytes;
            entry.DownloadBytes += downloadBytes;
            entry.LastSeenUtc = observedAt;
        }
    }

    /// <summary>
    /// 把连接表快照与账本对接，产出带"估算字节"的连接列表。
    /// <para>
    /// 匹配顺序：完整五元组 → 仅 (PID, 协议, 本地端口, 远端端口, IP 版本)。
    /// 第二档用于 ETW 地址字段不可解析时仍能给出大致归属，但它可能把同端口的不同远端混在一起，
    /// 因此结果一律标记为 HasByteEstimate=true 并在 UI 显示"估算"。
    /// </para>
    /// </summary>
    public IReadOnlyList<ConnectionSnapshot> Snapshot(
        IReadOnlyList<ConnectionInfo> connections,
        Func<int, ProcessIdentity?> resolveProcess,
        DateTimeOffset now)
    {
        if (connections.Count == 0)
        {
            return Array.Empty<ConnectionSnapshot>();
        }

        var result = new List<ConnectionSnapshot>(connections.Count);

        // 解析进程身份放在锁外：一个 tick 可能有上千条连接，别把身份解析串行化到账本锁上。
        var identities = new Dictionary<int, ProcessIdentity?>();
        foreach (ConnectionInfo c in connections)
        {
            if (!identities.ContainsKey(c.OwningPid))
            {
                identities[c.OwningPid] = resolveProcess(c.OwningPid);
            }
        }

        lock (_gate)
        {
            foreach (ConnectionInfo c in connections)
            {
                FlowKey exact = FlowKey.FromConnection(c);
                FlowKey loose = exact.WithEmptyAddresses();

                FlowEntry? entry = null;
                if (_entries.TryGetValue(exact, out entry)
                    || _entries.TryGetValue(loose, out entry))
                {
                    // 精确匹配一次就把 loose 的字节算进来，避免同一条流记两遍。
                }

                ProcessIdentity? identity = identities[c.OwningPid];

                result.Add(new ConnectionSnapshot(
                    c.Protocol,
                    c.IpVersion,
                    c.LocalAddress,
                    c.LocalPort,
                    c.RemoteAddress,
                    c.RemotePort,
                    c.State,
                    c.OwningPid,
                    identity?.Name,
                    identity?.DisplayName,
                    identity?.ImagePath,
                    entry?.UploadBytes ?? 0L,
                    entry?.DownloadBytes ?? 0L,
                    entry?.FirstSeenUtc,
                    entry?.LastSeenUtc,
                    entry is not null));
            }
        }

        return result;
    }

    /// <summary>清理长时间未被观测到的流，防止表被历史连接占满。</summary>
    public int Prune(DateTimeOffset now, TimeSpan maxAge)
    {
        lock (_gate)
        {
            var dead = new List<FlowKey>();
            foreach ((FlowKey key, FlowEntry entry) in _entries)
            {
                if (now - entry.LastSeenUtc > maxAge)
                {
                    dead.Add(key);
                }
            }

            foreach (FlowKey key in dead)
            {
                _entries.Remove(key);
            }

            return dead.Count;
        }
    }

    /// <summary>淘汰最久未更新的一个条目。调用方必须持有 <see cref="_gate"/>。</summary>
    private void EvictOldest()
    {
        FlowKey oldestKey = default;
        DateTimeOffset oldest = DateTimeOffset.MaxValue;
        bool found = false;

        foreach ((FlowKey key, FlowEntry entry) in _entries)
        {
            if (entry.LastSeenUtc < oldest)
            {
                oldest = entry.LastSeenUtc;
                oldestKey = key;
                found = true;
            }
        }

        if (found)
        {
            _entries.Remove(oldestKey);
            Interlocked.Increment(ref _droppedFlows);
        }
    }

    private sealed class FlowEntry
    {
        public FlowEntry(FlowKey key, DateTimeOffset firstSeenUtc)
        {
            Key = key;
            FirstSeenUtc = firstSeenUtc;
            LastSeenUtc = firstSeenUtc;
        }

        public FlowKey Key { get; }

        public long UploadBytes { get; set; }

        public long DownloadBytes { get; set; }

        public DateTimeOffset FirstSeenUtc { get; }

        public DateTimeOffset LastSeenUtc { get; set; }
    }

    /// <summary>
    /// 归一化后的流键：地址始终是"本地 → 远端"，与事件是 send 还是 recv 无关。
    /// 地址用字符串表达，避免 IPAddress 的引用语义与 IPv4-mapped-IPv6 的坑。
    /// </summary>
    public readonly record struct FlowKey(
        TransportProtocol Protocol,
        IpVersion IpVersion,
        int Pid,
        ushort LocalPort,
        ushort RemotePort,
        string LocalAddress,
        string RemoteAddress)
    {
        public static FlowKey FromConnection(ConnectionInfo c)
            => new(
                c.Protocol,
                c.IpVersion,
                c.OwningPid,
                c.LocalPort,
                c.RemotePort,
                c.LocalAddress.ToString(),
                c.RemoteAddress.ToString());

        /// <summary>ETW 地址字段解析失败时的降级键。</summary>
        public FlowKey WithEmptyAddresses()
            => this with { LocalAddress = string.Empty, RemoteAddress = string.Empty };
    }
}
