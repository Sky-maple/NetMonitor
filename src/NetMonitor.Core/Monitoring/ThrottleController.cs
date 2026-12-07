using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Models;

namespace NetMonitor.Core.Monitoring;

/// <summary>
/// 粗粒度限速器：速率超限时用防火墙规则短暂禁网，冷却后放开一个窗口再测。
/// <para>
/// 这是"节流"而非"平滑整形"——每秒的启停会让流量呈锯齿状。Windows Firewall 本身
/// 不提供按程序带宽上限；真正的平滑限速需要 WFP callout 内核驱动。
/// 这里选择诚实、可验证、不需要额外驱动的方案，并在 UI 明示其抖动特性。
/// </para>
/// </summary>
public sealed class ThrottleController
{
    /// <summary>超限后的禁网时长。太短会频繁抖动，太长会让用户觉得"卡死"。</summary>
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
            double rate = process is null ? 0d : process.UploadBytesPerSecond + process.DownloadBytesPerSecond;

            if (state.BlockedUntil > now)
            {
                // 还在冷却窗口，保持禁网。
                continue;
            }

            if (state.BlockedUntil != default)
            {
                // 冷却结束：放开一个探测窗口，看真实速率是否已经降下来。
                _manager.SetEnforcement(rule.AppPath, false);
                state.BlockedUntil = default;
                state.ProbeUntil = now + ProbeWindow;
                actions.Add($"恢复探测：{rule.DisplayName}");
                continue;
            }

            if (state.ProbeUntil > now)
            {
                continue;
            }

            if (process is not null && rule.LimitBytesPerSecond > 0 && rate > rule.LimitBytesPerSecond * 1.05d)
            {
                _manager.SetEnforcement(rule.AppPath, true);
                state.BlockedUntil = now + CoolDown;
                actions.Add($"超限节流：{rule.DisplayName} 当前 {rate / 1024d / 1024d:0.#} MB/s > " +
                            $"{rule.LimitBytesPerSecond / 1024d / 1024d:0.#} MB/s");
            }
        }

        LastActions = actions;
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
        public DateTimeOffset BlockedUntil { get; set; }

        public DateTimeOffset ProbeUntil { get; set; }
    }
}
