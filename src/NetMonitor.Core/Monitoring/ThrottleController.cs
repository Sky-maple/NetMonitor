using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Models;

namespace NetMonitor.Core.Monitoring;

/// <summary>
/// 粗粒度限速器：速率超限时用防火墙规则短暂禁网，冷却后放开一个窗口再测。
/// <para>
/// 上下行独立判定：上行超限只启停出站规则，下行超限只启停入站规则。
/// 这是"节流"而非"平滑整形"——每秒的启停会让流量呈锯齿状。Windows Firewall
/// 本身不提供按程序带宽上限；真正的平滑限速需要 WFP callout 内核驱动。
/// </para>
/// </summary>
public sealed class ThrottleController
{
    private static readonly TimeSpan CoolDown = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ProbeWindow = TimeSpan.FromSeconds(1);

    private readonly IControlManager _manager;
    private readonly IClock _clock;
    private readonly Dictionary<string, ThrottleState> _states = new(StringComparer.OrdinalIgnoreCase);

    public ThrottleController(IControlManager manager, IClock clock)
    {
        _manager = manager;
        _clock = clock;
    }

    public IReadOnlyList<string> LastActions { get; private set; } = Array.Empty<string>();

    public void Evaluate(MonitorSnapshot snapshot)
    {
        var actions = new List<string>();
        DateTimeOffset now = _clock.UtcNow;

        foreach (ControlRule rule in _manager.Rules)
        {
            if (rule.Mode != ControlMode.Throttled)
            {
                continue;
            }

            if (!_states.TryGetValue(rule.AppPath, out ThrottleState? state))
            {
                state = new ThrottleState();
                _states[rule.AppPath] = state;
            }

            ProcessSnapshot? process = FindProcess(snapshot, rule.AppPath);
            EvaluateDirection(
                rule,
                NetworkDirection.Outbound,
                process?.UploadBytesPerSecond ?? 0d,
                rule.EffectiveUpLimit,
                state.Up,
                now,
                actions);

            EvaluateDirection(
                rule,
                NetworkDirection.Inbound,
                process?.DownloadBytesPerSecond ?? 0d,
                rule.EffectiveDownLimit,
                state.Down,
                now,
                actions);
        }

        LastActions = actions;
    }

    private void EvaluateDirection(
        ControlRule rule,
        NetworkDirection direction,
        double rate,
        long limit,
        DirectionState state,
        DateTimeOffset now,
        List<string> actions)
    {
        string arrow = direction == NetworkDirection.Outbound ? "↑" : "↓";

        if (limit <= 0)
        {
            return; // 该方向不限速
        }

        if (state.BlockedUntil > now)
        {
            return; // 冷却窗口内，保持该方向禁网
        }

        if (state.BlockedUntil != default)
        {
            _manager.SetEnforcement(rule.AppPath, direction, false);
            state.BlockedUntil = default;
            state.ProbeUntil = now + ProbeWindow;
            actions.Add($"恢复{arrow}探测：{rule.DisplayName}");
            return;
        }

        if (state.ProbeUntil > now)
        {
            return;
        }

        if (rate > limit * 1.05d)
        {
            _manager.SetEnforcement(rule.AppPath, direction, true);
            state.BlockedUntil = now + CoolDown;
            actions.Add($"超限{arrow}节流：{rule.DisplayName} 当前 {rate / 1024d / 1024d:0.#} MB/s > " +
                        $"{limit / 1024d / 1024d:0.#} MB/s");
        }
    }

    private static ProcessSnapshot? FindProcess(MonitorSnapshot snapshot, string appPath)
    {
        foreach (ProcessSnapshot process in snapshot.Processes)
        {
            if (string.Equals(process.ImagePath, appPath, StringComparison.OrdinalIgnoreCase))
            {
                return process;
            }
        }

        return null;
    }

    private sealed class ThrottleState
    {
        public DirectionState Up { get; } = new();

        public DirectionState Down { get; } = new();
    }

    private sealed class DirectionState
    {
        public DateTimeOffset BlockedUntil { get; set; }

        public DateTimeOffset ProbeUntil { get; set; }
    }
}
