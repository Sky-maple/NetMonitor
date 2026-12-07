using Microsoft.Win32;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Extensions.Logging;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Models;

namespace NetMonitor.Capture.Firewall;

/// <summary>
/// 基于 Windows Firewall（NetFwPolicy2 COM）的真实联网控制。
/// <para>
/// 为什么用 COM 而不是 UI 状态：写入的是系统防火墙规则，可以用
/// <c>netsh advfirewall firewall show rule name=NetMonitor-*</c> 独立验证。
/// </para>
/// <para>
/// 为什么不声明强类型 COM 接口：不同 Windows 版本的 IID 有差异，用 ProgID + dynamic
/// 让运行时按注册表解析，兼容性更好，也避免手写 GUID 出错导致静默失败。
/// </para>
/// <para>
/// 限速的诚实说明：Windows Firewall 没有内置的"按程序限速"。这里用 1 秒窗口测速 +
/// 规则启停做<b>粗粒度节流</b>，抖动在秒级；平滑整形需要 WFP callout 内核驱动，不在本项目范围。
/// </para>
/// </summary>
public sealed class FirewallControlManager : IControlManager
{
    private const string PolicyProgId = "HNetCfg.FwPolicy2";
    private const string RuleProgId = "HNetCfg.FwRule";
    private const int NetFwDirectionOut = 1;
    private const int NetFwDirectionIn = 0;
    private const int NetFwActionBlock = 0;
    private const int NetFwProfileAll = unchecked((int)0x7FFFFFFF);

    private readonly IControlRuleStore _store;
    private readonly ILogger<FirewallControlManager> _logger;
    private readonly object _gate = new();
    private readonly List<ControlRule> _rules;

    public FirewallControlManager(IControlRuleStore store, ILogger<FirewallControlManager> logger)
    {
        _store = store;
        _logger = logger;
        _rules = _store.Load().ToList();

        // 启动时把库里的规则与系统防火墙对齐：上次退出前没来得及删除的残留要清掉。
        foreach (ControlRule rule in _rules)
        {
            if (rule.Mode == ControlMode.Unrestricted)
            {
                continue;
            }

            try
            {
                EnsureSystemState(rule);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "启动时校验防火墙规则失败：{App}", rule.AppPath);
            }
        }
    }

    public bool IsAdministrator
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public IReadOnlyList<ControlRule> Rules
    {
        get
        {
            lock (_gate)
            {
                return _rules.ToArray();
            }
        }
    }

    public bool IsEnforced(string appPath)
    {
        lock (_gate)
        {
            ControlRule? rule = _rules.FirstOrDefault(r =>
                string.Equals(r.AppPath, appPath, StringComparison.OrdinalIgnoreCase));
            return rule?.Enforced ?? false;
        }
    }

    public void Apply(ControlRule rule)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rule.AppPath);

        if (!IsAdministrator)
        {
            _store.AppendAudit(rule.AppPath, "拒绝", "需要管理员权限", DateTimeOffset.UtcNow);
            throw new UnauthorizedAccessException("联网控制需要管理员权限。请以管理员身份重新启动 NetMonitor。");
        }

        lock (_gate)
        {
            RemoveFirewallRules(rule.AppPath);

            if (rule.Mode != ControlMode.Unrestricted)
            {
                // Blocked 规则默认启用；Throttled 规则先关闭，由节流器按需启停。
                bool enabledAtStart = rule.Mode == ControlMode.Blocked;
                AddFirewallRules(rule, enabledAtStart);
            }

            int index = _rules.FindIndex(r =>
                string.Equals(r.AppPath, rule.AppPath, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                _rules[index] = rule;
            }
            else
            {
                _rules.Add(rule);
            }

            _store.Save(rule);
            _store.AppendAudit(rule.AppPath, rule.Mode.ToString(), rule.Reason ?? rule.ModeText, DateTimeOffset.UtcNow);
            _logger.LogInformation("联网控制已应用：{App} → {Mode}", rule.AppPath, rule.Mode);
        }
    }

    /// <summary>
    /// 批量应用：一次取得防火墙规则集合，循环增删，最后统一持久化。
    /// 比循环调用 <see cref="Apply"/> 少 N-1 次 COM 枚举，软件多时差别明显。
    /// </summary>
    public IReadOnlyList<ControlResult> ApplyBatch(IReadOnlyList<ControlRule> rules)
    {
        if (!IsAdministrator)
        {
            foreach (ControlRule rule in rules)
            {
                _store.AppendAudit(rule.AppPath, "拒绝", "需要管理员权限", DateTimeOffset.UtcNow);
            }

            throw new UnauthorizedAccessException("联网控制需要管理员权限。请以管理员身份重新启动 NetMonitor。");
        }

        var results = new List<ControlResult>(rules.Count);
        var now = DateTimeOffset.UtcNow;

        lock (_gate)
        {
            dynamic firewallRules = GetRules();

            foreach (ControlRule rule in rules)
            {
                try
                {
                    RemoveFirewallRules(rule.AppPath, firewallRules);
                    if (rule.Mode != ControlMode.Unrestricted)
                    {
                        bool enabledAtStart = rule.Mode == ControlMode.Blocked;
                        AddFirewallRules(rule, enabledAtStart, firewallRules);
                    }

                    int index = _rules.FindIndex(r =>
                        string.Equals(r.AppPath, rule.AppPath, StringComparison.OrdinalIgnoreCase));
                    if (index >= 0)
                    {
                        _rules[index] = rule;
                    }
                    else
                    {
                        _rules.Add(rule);
                    }

                    _store.AppendAudit(rule.AppPath, rule.Mode.ToString(), rule.Reason ?? rule.ModeText, now);
                    results.Add(ControlResult.Ok(rule.AppPath, rule.ModeText));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "批量控制失败：{App}", rule.AppPath);
                    _store.AppendAudit(rule.AppPath, "失败", ex.Message, now);
                    results.Add(ControlResult.Fail(rule.AppPath, ex.Message));
                }
            }

            // 一次事务写入所有成功的规则。
            IReadOnlyList<ControlRule> accepted = results.Where(r => r.Success)
                .Select(r => _rules.First(x => string.Equals(x.AppPath, r.AppPath, StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            _store.SaveBatch(accepted);
        }

        return results;
    }

    public IReadOnlyList<ControlResult> RemoveBatch(IReadOnlyList<string> appPaths)
    {
        var results = new List<ControlResult>(appPaths.Count);
        var now = DateTimeOffset.UtcNow;

        lock (_gate)
        {
            dynamic firewallRules = GetRules();
            foreach (string appPath in appPaths)
            {
                try
                {
                    RemoveFirewallRules(appPath, firewallRules);
                    int index = _rules.FindIndex(r =>
                        string.Equals(r.AppPath, appPath, StringComparison.OrdinalIgnoreCase));
                    if (index >= 0)
                    {
                        _rules.RemoveAt(index);
                    }

                    _store.Delete(appPath);
                    _store.AppendAudit(appPath, "恢复联网", "批量恢复：已删除防火墙规则", now);
                    results.Add(ControlResult.Ok(appPath, "已恢复联网"));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "批量恢复失败：{App}", appPath);
                    results.Add(ControlResult.Fail(appPath, ex.Message));
                }
            }
        }

        return results;
    }

    public void Remove(string appPath)
    {
        lock (_gate)
        {
            RemoveFirewallRules(appPath);

            int index = _rules.FindIndex(r =>
                string.Equals(r.AppPath, appPath, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                _rules.RemoveAt(index);
            }

            _store.Delete(appPath);
            _store.AppendAudit(appPath, "恢复联网", "已删除防火墙规则", DateTimeOffset.UtcNow);
            _logger.LogInformation("已恢复联网：{App}", appPath);
        }
    }

    public void SetEnforcement(string appPath, bool enforced)
    {
        SetEnforcement(appPath, NetworkDirection.Outbound, enforced);
        SetEnforcement(appPath, NetworkDirection.Inbound, enforced);
    }

    /// <summary>方向级启停：出站只改 OUT 规则，入站只改 IN 规则。</summary>
    public void SetEnforcement(string appPath, NetworkDirection direction, bool enforced)
    {
        if (!IsAdministrator)
        {
            return;
        }

        lock (_gate)
        {
            ControlRule? rule = _rules.FirstOrDefault(r =>
                string.Equals(r.AppPath, appPath, StringComparison.OrdinalIgnoreCase));
            if (rule is null || rule.Mode != ControlMode.Throttled)
            {
                return;
            }

            dynamic rules = GetRules();
            string target = RuleName(appPath, isOutbound: direction == NetworkDirection.Outbound);

            foreach (object? item in rules)
            {
                if (item is null)
                {
                    continue;
                }

                dynamic existing = item;
                string? name = existing.Name as string;
                if (string.Equals(name, target, StringComparison.OrdinalIgnoreCase))
                {
                    existing.Enabled = enforced;
                }
            }

            // Enforced 字段表示"至少一个方向正在节流"，供 UI 展示。
            bool anyEnforced = direction == NetworkDirection.Outbound
                ? enforced || rule.InboundThrottled
                : enforced || rule.OutboundThrottled;
            ControlRule updated = rule with
            {
                Enforced = anyEnforced,
                OutboundThrottled = direction == NetworkDirection.Outbound ? enforced : rule.OutboundThrottled,
                InboundThrottled = direction == NetworkDirection.Inbound ? enforced : rule.InboundThrottled,
            };
            int idx = _rules.IndexOf(rule);
            _rules[idx] = updated;
            _store.Save(updated);
        }
    }

    private void EnsureSystemState(ControlRule rule)
    {
        dynamic rules = GetRules();
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (object? item in rules)
        {
            if (item is not null)
            {
                dynamic existing = item;
                if (existing.Name is string name)
                {
                    names.Add(name);
                }
            }
        }

        string outbound = RuleName(rule.AppPath, true);
        string inbound = RuleName(rule.AppPath, false);
        if (!names.Contains(outbound) || !names.Contains(inbound))
        {
            RemoveFirewallRules(rule.AppPath);
            AddFirewallRules(rule, rule.Enforced);
        }
    }

    private void AddFirewallRules(ControlRule rule, bool enabled, dynamic? rules = null)
    {
        rules ??= GetRules();
        AddOne(rules, RuleName(rule.AppPath, true), NetFwDirectionOut, rule, enabled);
        AddOne(rules, RuleName(rule.AppPath, false), NetFwDirectionIn, rule, enabled);
    }

    private static void AddOne(dynamic rules, string name, int direction, ControlRule rule, bool enabled)
    {
        Type ruleType = GetComType(RuleProgId);

        dynamic firewallRule = Activator.CreateInstance(ruleType)!;
        firewallRule.Name = name;
        firewallRule.Description = $"NetMonitor 联网控制 · {rule.ModeText} · {rule.AppPath}";
        firewallRule.ApplicationName = rule.AppPath;
        firewallRule.Direction = direction;
        firewallRule.Action = NetFwActionBlock;
        firewallRule.Enabled = enabled;
        firewallRule.Profiles = NetFwProfileAll;
        rules.Add(firewallRule);
    }

    private static void RemoveFirewallRules(string appPath, dynamic? rules = null)
    {
        rules ??= GetRules();
        string outbound = RuleName(appPath, true);
        string inbound = RuleName(appPath, false);

        // 先枚举再删，避免枚举过程中集合被修改。
        var toRemove = new List<string>();
        foreach (object? item in rules)
        {
            if (item is null)
            {
                continue;
            }

            dynamic existing = item;
            string? name = existing.Name as string;
            if (string.Equals(name, outbound, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, inbound, StringComparison.OrdinalIgnoreCase))
            {
                toRemove.Add(name!);
            }
        }

        foreach (string name in toRemove)
        {
            rules.Remove(name);
        }
    }

    private static dynamic GetRules()
    {
        Type policyType = GetComType(PolicyProgId);

        dynamic policy = Activator.CreateInstance(policyType)!;
        return policy.Rules;
    }

    /// <summary>
    /// .NET Core 没有 Type.GetTypeFromProgID，从注册表取 ProgID 对应的 CLSID 再拿类型。
    /// 这样既不用手写 IID/GUID，也能在 COM 组件缺失时给出明确错误。
    /// </summary>
    private static Type GetComType(string progId)
    {
        using RegistryKey? key = Registry.ClassesRoot.OpenSubKey(progId + "\\CLSID");
        string? clsid = key?.GetValue(null) as string;

        if (string.IsNullOrEmpty(clsid) || !Guid.TryParse(clsid, out Guid guid))
        {
            throw new PlatformNotSupportedException(
                $"本机注册表中找不到 {progId}，无法管理 Windows Firewall。");
        }

        return Type.GetTypeFromCLSID(guid)
               ?? throw new PlatformNotSupportedException($"无法加载 {progId} 的 COM 类型。");
    }

    /// <summary>规则名不含路径，避免路径里的特殊字符导致 netsh 解析困难。</summary>
    internal static string RuleName(string appPath, bool isOutbound)
    {
        string normalized = appPath.Trim().ToLowerInvariant();
        string hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(normalized)))[..12];
        return $"NetMonitor-{hash}-{(isOutbound ? "OUT" : "IN")}";
    }
}
