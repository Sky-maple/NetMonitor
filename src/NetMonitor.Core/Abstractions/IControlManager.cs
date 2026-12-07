namespace NetMonitor.Core.Abstractions;

public enum ControlMode
{
    /// <summary>不限制。</summary>
    Unrestricted,

    /// <summary>完全禁网（Windows Firewall 出站 + 入站 BLOCK 规则）。</summary>
    Blocked,

    /// <summary>
    /// 粗粒度限速：按 1 秒窗口测速，超过阈值时用防火墙启停做节流。
    /// 这是"节流"不是"平滑整形"，秒级抖动是预期的。
    /// </summary>
    Throttled,
}

public sealed record ControlRule(
    string AppPath,
    string DisplayName,
    ControlMode Mode,
    long LimitBytesPerSecond,
    DateTimeOffset CreatedUtc,
    string? Reason,
    bool Enforced)
{
    public string ModeText => Mode switch
    {
        ControlMode.Blocked => "已禁网",
        ControlMode.Throttled => $"限速 {LimitBytesPerSecond / 1024d / 1024d:0.#} MB/s",
        _ => "不限制",
    };
}

/// <summary>控制规则的持久化与审计。</summary>
public interface IControlRuleStore
{
    IReadOnlyList<ControlRule> Load();

    void Save(ControlRule rule);

    void Delete(string appPath);

    void AppendAudit(string appPath, string action, string detail, DateTimeOffset utc);

    IReadOnlyList<string> GetAudit(int take);
}

/// <summary>
/// 联网控制接口。实现必须真的调用 Windows Firewall / WFP，
/// 绝不允许"只在 UI 里改个状态"的假实现。
/// </summary>
public interface IControlManager
{
    bool IsAdministrator { get; }

    IReadOnlyList<ControlRule> Rules { get; }

    /// <summary>当前规则是否真的被防火墙执行（规则 Enabled = true）。</summary>
    bool IsEnforced(string appPath);

    void Apply(ControlRule rule);

    void Remove(string appPath);

    /// <summary>开关已有的限速规则，供节流器每秒调整；不改变规则配置本身。</summary>
    void SetEnforcement(string appPath, bool enforced);
}
