using NetMonitor.Core.Models;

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

/// <summary>
/// 一条联网控制规则，按<b>程序路径</b>而非 PID（进程重启后仍然生效）。
/// <para>
/// 上下行限额独立：<see cref="UploadBytesPerSecond"/> / <see cref="DownloadBytesPerSecond"/>
/// 分别为 0 时表示不限该方向；二者都为 0 时退化为旧版的合计限速
/// <see cref="LimitBytesPerSecond"/>，保持向后兼容。
/// </para>
/// </summary>
public sealed record ControlRule(
    string AppPath,
    string DisplayName,
    ControlMode Mode,
    long LimitBytesPerSecond,
    DateTimeOffset CreatedUtc,
    string? Reason,
    bool Enforced,
    long UploadBytesPerSecond = 0,
    long DownloadBytesPerSecond = 0,
    bool OutboundThrottled = false,
    bool InboundThrottled = false)
{
    public string ModeText => Mode switch
    {
        ControlMode.Blocked => "已禁网",
        ControlMode.Throttled => BuildThrottleText(),
        _ => "不限制",
    };

    /// <summary>上行有效限额（0 = 不限）。</summary>
    public long EffectiveUpLimit => UploadBytesPerSecond > 0 ? UploadBytesPerSecond : LimitBytesPerSecond;

    /// <summary>下行有效限额（0 = 不限）。</summary>
    public long EffectiveDownLimit => DownloadBytesPerSecond > 0 ? DownloadBytesPerSecond : LimitBytesPerSecond;

    private string BuildThrottleText()
    {
        string up = UploadBytesPerSecond > 0 ? Format(UploadBytesPerSecond) : "不限";
        string down = DownloadBytesPerSecond > 0 ? Format(DownloadBytesPerSecond) : "不限";
        return $"限速 ↑{up} ↓{down}";
    }

    private static string Format(long bytesPerSecond)
        => bytesPerSecond >= 1024L * 1024
            ? $"{bytesPerSecond / 1024d / 1024d:0.#} MB/s"
            : $"{bytesPerSecond / 1024d:0.#} KB/s";
}

/// <summary>控制规则的持久化与审计。</summary>
public interface IControlRuleStore
{
    IReadOnlyList<ControlRule> Load();

    void Save(ControlRule rule);

    void Delete(string appPath);

    /// <summary>批量保存（事务），返回受影响条数。</summary>
    int SaveBatch(IReadOnlyList<ControlRule> rules) => SaveBatchCore(rules);

    private int SaveBatchCore(IReadOnlyList<ControlRule> rules)
    {
        int count = 0;
        foreach (ControlRule rule in rules)
        {
            Save(rule);
            count++;
        }

        return count;
    }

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

    /// <summary>按方向开关规则（出站/入站独立），供上下行分别限速使用。</summary>
    void SetEnforcement(string appPath, NetworkDirection direction, bool enforced)
        => SetEnforcement(appPath, enforced);

    /// <summary>
    /// 批量应用规则。逐条报告失败，不因为某一条失败而丢弃其余结果。
    /// 默认实现供测试桩使用；真实实现（FirewallControlManager）用事务化 COM 操作。
    /// </summary>
    IReadOnlyList<ControlResult> ApplyBatch(IReadOnlyList<ControlRule> rules)
    {
        var result = new List<ControlResult>(rules.Count);
        foreach (ControlRule rule in rules)
        {
            try
            {
                Apply(rule);
                result.Add(ControlResult.Ok(rule.AppPath, rule.ModeText));
            }
            catch (Exception ex)
            {
                result.Add(ControlResult.Fail(rule.AppPath, ex.Message));
            }
        }

        return result;
    }

    /// <summary>批量恢复（删除规则）。同样逐条报告。</summary>
    IReadOnlyList<ControlResult> RemoveBatch(IReadOnlyList<string> appPaths)
    {
        var result = new List<ControlResult>(appPaths.Count);
        foreach (string appPath in appPaths)
        {
            try
            {
                Remove(appPath);
                result.Add(ControlResult.Ok(appPath, "已恢复联网"));
            }
            catch (Exception ex)
            {
                result.Add(ControlResult.Fail(appPath, ex.Message));
            }
        }

        return result;
    }
}
