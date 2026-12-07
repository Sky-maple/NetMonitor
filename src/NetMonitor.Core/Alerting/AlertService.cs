using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Models;
using NetMonitor.Core.Options;

namespace NetMonitor.Core.Alerting;

/// <summary>
/// 告警编排：订阅快照，跑规则，做冷却与去重，保存最近若干条。
/// <para>
/// 规则是纯函数，这里只持有"见过哪些进程"和"上次告警时间"两类状态，
/// 因此可以用假时钟 + 假快照完整单测，不需要 ETW 或 UI。
/// </para>
/// </summary>
public sealed class AlertService
{
    private const int MaxHistory = 200;

    private readonly IReadOnlyList<IAlertRule> _rules;
    private readonly AlertOptions _options;
    private readonly object _gate = new();

    private readonly HashSet<ProcessKey> _knownProcesses = new();
    private readonly Dictionary<string, DateTimeOffset> _lastEmit = new(StringComparer.Ordinal);
    private readonly List<AlertEvent> _history = new();

    private event EventHandler<AlertEvent>? _alertRaised;

    public AlertService(AlertOptions options, IClock clock, IReadOnlyList<IAlertRule>? rules = null)
    {
        _options = options;
        Clock = clock;
        _rules = rules ?? new IAlertRule[]
        {
            new ThroughputThresholdRule(),
            new NewProcessOnlineRule(),
            new UnknownProcessRule(),
        };
    }

    private IClock Clock { get; }

    public event EventHandler<AlertEvent> AlertRaised
    {
        add
        {
            lock (_gate)
            {
                _alertRaised += value;
            }
        }
        remove
        {
            lock (_gate)
            {
                _alertRaised -= value;
            }
        }
    }

    public IReadOnlyList<AlertEvent> History
    {
        get
        {
            lock (_gate)
            {
                return _history.ToArray();
            }
        }
    }

    /// <summary>对一份快照评估所有规则。每条规则每轮最多产生一条告警。</summary>
    public IReadOnlyList<AlertEvent> Evaluate(MonitorSnapshot snapshot)
    {
        if (!_options.Enabled)
        {
            return Array.Empty<AlertEvent>();
        }

        HashSet<ProcessKey> known;
        lock (_gate)
        {
            known = new HashSet<ProcessKey>(_knownProcesses);
        }

        var context = new AlertContext(snapshot, _options, known);
        var produced = new List<AlertEvent>();

        foreach (IAlertRule rule in _rules)
        {
            try
            {
                if (rule.Evaluate(in context, out AlertEvent? alert) && alert is not null)
                {
                    produced.Add(alert);
                }
            }
            catch
            {
                // 规则必须是纯函数，真抛了也不能拖垮监控循环；这类异常由调用方记录。
            }
        }

        var accepted = new List<AlertEvent>();
        lock (_gate)
        {
            foreach (AlertEvent alert in produced)
            {
                if (_lastEmit.TryGetValue(alert.Id, out DateTimeOffset last)
                    && Clock.UtcNow - last < TimeSpan.FromSeconds(Math.Max(1, _options.CooldownSeconds)))
                {
                    continue;
                }

                _lastEmit[alert.Id] = Clock.UtcNow;
                _history.Insert(0, alert);
                if (_history.Count > MaxHistory)
                {
                    _history.RemoveAt(_history.Count - 1);
                }

                accepted.Add(alert);
            }

            foreach (ProcessSnapshot process in snapshot.Processes)
            {
                _knownProcesses.Add(process.Key);
            }
        }

        foreach (AlertEvent alert in accepted)
        {
            _alertRaised?.Invoke(this, alert);
        }

        return accepted;
    }
}
