using NetMonitor.Core.Models;

namespace NetMonitor.Core.Accounting;

/// <summary>进程累计流量的一次只读采样（值类型，复制出去后与采集线程无关）。</summary>
public readonly record struct ProcessTrafficTick(
    ProcessKey Key,
    long UploadBytes,
    long DownloadBytes,
    DateTimeOffset FirstOnlineAt);

/// <summary>
/// 进程级流量累加器（L2）。
/// <para>
/// 写者是 ETW 消费线程（单线程），读者是 1 秒一次的定时器线程。
/// 用一把极短的 lock 而不是 ConcurrentDictionary，原因：
/// </para>
/// <list type="bullet">
/// <item>ETW 满载时可达数万事件/秒，每次事件都要"取条目 + 加两次 long"；</item>
/// <item>ConcurrentDictionary 的 GetOrAdd 会分配闭包、走更重的路径；</item>
/// <item>无争用时的 lock 只有 ~20ns，且临界区里没有 IO、没有分配，持锁时间极短。</item>
/// </list>
/// <para>
/// 唯一的读者每秒一次、每次复制几百个条目，完全不会阻塞写者。
/// </para>
/// </summary>
public sealed class TrafficStore
{
    private readonly object _gate = new();
    private readonly Dictionary<ProcessKey, Entry> _entries = new();
    private long _droppedEvents;

    /// <summary>
    /// 累加一次流量。上传/下载可以只给一个方向，另一个给 0。
    /// </summary>
    public void Add(in ProcessKey key, long uploadBytes, long downloadBytes, DateTimeOffset now)
    {
        if (uploadBytes <= 0 && downloadBytes <= 0)
        {
            return;
        }

        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out Entry? entry))
            {
                entry = new Entry(key, now);
                _entries[key] = entry;
            }

            entry.UploadBytes += uploadBytes;
            entry.DownloadBytes += downloadBytes;
        }
    }

    /// <summary>当前被跟踪的进程实例数（含已退出但仍有累计值的）。</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>取一次只读快照。调用方拿到的是新数组，之后可以随意遍历。</summary>
    public ProcessTrafficTick[] Snapshot()
    {
        lock (_gate)
        {
            var result = new ProcessTrafficTick[_entries.Count];
            int i = 0;
            foreach (Entry entry in _entries.Values)
            {
                result[i++] = new ProcessTrafficTick(
                    entry.Key,
                    entry.UploadBytes,
                    entry.DownloadBytes,
                    entry.FirstOnline);
            }

            return result;
        }
    }

    /// <summary>
    /// 清理已退出进程的条目，防止长跑的监控进程内存缓慢增长。
    /// </summary>
    /// <param name="keep">返回 true 表示保留。</param>
    /// <returns>被清除的条目数。</returns>
    public int Prune(Func<ProcessKey, bool> keep)
    {
        lock (_gate)
        {
            List<ProcessKey>? dead = null;
            foreach (ProcessKey key in _entries.Keys)
            {
                if (!keep(key))
                {
                    (dead ??= new List<ProcessKey>()).Add(key);
                }
            }

            if (dead is null)
            {
                return 0;
            }

            foreach (ProcessKey key in dead)
            {
                _entries.Remove(key);
            }

            return dead.Count;
        }
    }

    /// <summary>把丢失的 ETW 事件数报上去，UI 需要据此告警而不是假装数据完整。</summary>
    public void AddDroppedEvents(long count)
    {
        if (count > 0)
        {
            Interlocked.Add(ref _droppedEvents, count);
        }
    }

    public long DroppedEvents => Interlocked.Read(ref _droppedEvents);

    private sealed class Entry
    {
        public Entry(ProcessKey key, DateTimeOffset firstOnline)
        {
            Key = key;
            FirstOnline = firstOnline;
        }

        public ProcessKey Key { get; }

        public long UploadBytes { get; set; }

        public long DownloadBytes { get; set; }

        public DateTimeOffset FirstOnline { get; }
    }
}
