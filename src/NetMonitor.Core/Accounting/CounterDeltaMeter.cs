namespace NetMonitor.Core.Accounting;

/// <summary>
/// 把一个"单调递增的累计计数器"换算成每轮增量与速率。
/// <para>
/// 两种数据源都用它：网卡层的 InOctets/OutOctets，进程层的 ETW 累计字节。
/// 这样"速率"这一层的语义完全一致，只有"计数器从哪来"不同。
/// </para>
/// <para>注意：计数器可能重置（网卡禁用重启用、系统休眠唤醒），此时增量为负，
/// 必须按 0 处理而不是把负值当成流量。</para>
/// </summary>
public sealed class CounterDeltaMeter
{
    private long _baseline;
    private bool _hasBaseline;
    private long _accumulated;

    /// <summary>本轮增量（字节）。</summary>
    public long LastDelta { get; private set; }

    /// <summary>自第一次采样以来的累计增量。</summary>
    public long Accumulated => _accumulated;

    public bool HasBaseline => _hasBaseline;

    /// <summary>
    /// 输入当前累计值，返回本轮增量。第一次调用只建立基线，返回 0。
    /// </summary>
    public long Observe(long current)
    {
        if (!_hasBaseline)
        {
            _baseline = current;
            _hasBaseline = true;
            LastDelta = 0;
            return 0;
        }

        long delta = current - _baseline;
        if (delta < 0)
        {
            // 计数器回退 = 重置。丢弃这一轮，把基线拉回当前值。
            delta = 0;
        }

        _baseline = current;
        LastDelta = delta;
        _accumulated += delta;
        return delta;
    }

    /// <summary>增量 → 每秒速率。间隔非法时返回 0，避免出现 Infinity/NaN 污染 UI。</summary>
    public static double ToRate(long delta, TimeSpan elapsed)
    {
        double seconds = elapsed.TotalSeconds;
        if (delta <= 0 || seconds <= 0d || double.IsNaN(seconds) || double.IsInfinity(seconds))
        {
            return 0d;
        }

        return delta / seconds;
    }
}
