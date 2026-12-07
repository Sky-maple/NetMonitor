using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using NetMonitor.App.Services;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Formatting;
using NetMonitor.Core.Models;

namespace NetMonitor.App.ViewModels;

/// <summary>
/// 网络管理页：禁网 / 恢复 / 粗粒度限速，全部落到 Windows Firewall 规则。
/// <para>
/// 所有改变系统状态的动作都必须二次确认，并且成功后立即刷新规则列表与审计日志。
/// </para>
/// </summary>
public sealed class NetworkControlViewModel : ViewModelBase
{
    private readonly IControlManager _manager;
    private readonly IControlRuleStore _store;
    private readonly IConfirmationService _confirmation;
    private readonly ISnapshotSource _source;
    private readonly Dictionary<string, ControlProcessRow> _rows = new(StringComparer.OrdinalIgnoreCase);

    private ControlProcessRow? _selectedProcess;
    private double _limitMbps = 5d;
    private string _reason = string.Empty;
    private string _statusText = string.Empty;
    private string _auditText = "(暂无审计记录)";

    public NetworkControlViewModel(
        IControlManager manager,
        IControlRuleStore store,
        IConfirmationService confirmation,
        ISnapshotSource source)
    {
        _manager = manager;
        _store = store;
        _confirmation = confirmation;
        _source = source;

        Processes = new ObservableCollection<ControlProcessRow>();
        Rules = new ObservableCollection<ControlRule>();
        BlockCommand = new RelayCommand(Block, CanBlock);
        LimitCommand = new RelayCommand(Limit, CanLimit);
        RestoreCommand = new RelayCommand<ControlRule>(Restore);
        RefreshCommand = new RelayCommand(RefreshAll);

        source.SnapshotReady += OnSnapshotReady;
        RefreshAll();
    }

    public ObservableCollection<ControlProcessRow> Processes { get; }

    public ObservableCollection<ControlRule> Rules { get; }

    public RelayCommand BlockCommand { get; }

    public RelayCommand LimitCommand { get; }

    public RelayCommand<ControlRule> RestoreCommand { get; }

    public RelayCommand RefreshCommand { get; }

    public ControlProcessRow? SelectedProcess
    {
        get => _selectedProcess;
        set
        {
            if (SetProperty(ref _selectedProcess, value))
            {
                BlockCommand.NotifyCanExecuteChanged();
                LimitCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public double LimitMbps
    {
        get => _limitMbps;
        set => SetProperty(ref _limitMbps, Math.Clamp(value, 0.1d, 10240d));
    }

    public string Reason
    {
        get => _reason;
        set => SetProperty(ref _reason, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string AuditText
    {
        get => _auditText;
        private set => SetProperty(ref _auditText, value);
    }

    public bool IsAdministrator => _manager.IsAdministrator;

    private void OnSnapshotReady(object? sender, MonitorSnapshot snapshot)
        => OnUiThread(() => ApplyProcesses(snapshot));

    private void ApplyProcesses(MonitorSnapshot snapshot)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (ProcessSnapshot process in snapshot.Processes)
        {
            if (string.IsNullOrWhiteSpace(process.ImagePath))
            {
                continue;
            }

            string key = process.ImagePath;
            seen.Add(key);

            if (_rows.TryGetValue(key, out ControlProcessRow? existing))
            {
                existing.Update(process);
            }
            else
            {
                var row = new ControlProcessRow(process);
                _rows[key] = row;
                Processes.Add(row);
            }
        }

        if (Processes.Count != seen.Count)
        {
            List<string>? dead = null;
            foreach (string key in _rows.Keys)
            {
                if (!seen.Contains(key))
                {
                    (dead ??= new List<string>()).Add(key);
                }
            }

            if (dead is not null)
            {
                foreach (string key in dead)
                {
                    if (_rows.Remove(key, out ControlProcessRow? row))
                    {
                        Processes.Remove(row);
                    }
                }
            }
        }
    }

    private bool CanBlock() => SelectedProcess is not null && IsAdministrator;

    private bool CanLimit() => SelectedProcess is not null && IsAdministrator && LimitMbps > 0;

    private void Block()
    {
        ControlProcessRow? row = SelectedProcess;
        if (row is null)
        {
            return;
        }

        bool confirmed = _confirmation.Confirm(
            "确认禁止联网",
            $"将创建 Windows Firewall 规则，禁止以下程序的所有出站与入站连接：\n\n" +
            $"{row.DisplayName}\n{row.ImagePath}\n\n" +
            $"规则可以随时在下方“已生效控制”列表中一键恢复。是否继续？",
            dangerous: true);

        if (!confirmed)
        {
            StatusText = "已取消禁网操作。";
            return;
        }

        Execute(() =>
        {
            _manager.Apply(new ControlRule(
                row.ImagePath,
                row.DisplayName,
                ControlMode.Blocked,
                0,
                DateTimeOffset.UtcNow,
                Reason,
                true));
            StatusText = $"已禁止 {row.DisplayName} 联网（系统防火墙规则已生效）。";
        });
    }

    private void Limit()
    {
        ControlProcessRow? row = SelectedProcess;
        if (row is null)
        {
            return;
        }

        long bps = (long)(LimitMbps * 1024d * 1024d);
        bool confirmed = _confirmation.Confirm(
            "确认设置流量上限",
            $"将对以下程序启用粗粒度限速：\n\n{row.DisplayName}\n{row.ImagePath}\n\n" +
            $"上限 {LimitMbps:0.0} MB/s。\n" +
            "实现方式：每秒检测速率，超限时短暂启用防火墙 BLOCK 规则，随后放开探测。\n" +
            "这不是平滑整形，会出现秒级锯齿；平滑限速需要 WFP 内核驱动。\n\n是否继续？",
            dangerous: false);

        if (!confirmed)
        {
            StatusText = "已取消限速操作。";
            return;
        }

        Execute(() =>
        {
            _manager.Apply(new ControlRule(
                row.ImagePath,
                row.DisplayName,
                ControlMode.Throttled,
                bps,
                DateTimeOffset.UtcNow,
                Reason,
                false));
            StatusText = $"已对 {row.DisplayName} 设置 {LimitMbps:0.0} MB/s 上限（粗粒度节流）。";
        });
    }

    private void Restore(ControlRule? rule)
    {
        if (rule is null)
        {
            return;
        }

        bool confirmed = _confirmation.Confirm(
            "确认恢复联网",
            $"将删除以下程序的 NetMonitor 防火墙规则，恢复其正常联网：\n\n" +
            $"{rule.DisplayName}\n{rule.AppPath}\n\n是否继续？",
            dangerous: false);

        if (!confirmed)
        {
            StatusText = "已取消恢复操作。";
            return;
        }

        Execute(() =>
        {
            _manager.Remove(rule.AppPath);
            StatusText = $"已恢复 {rule.DisplayName} 的联网。";
        });
    }

    private void Execute(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            StatusText = "操作失败：" + ex.Message;
        }
        finally
        {
            RefreshAll();
        }
    }

    private void RefreshAll()
    {
        OnUiThread(() =>
        {
            Rules.Clear();
            foreach (ControlRule rule in _manager.Rules)
            {
                Rules.Add(rule);
            }

            var audit = _store.GetAudit(30);
            AuditText = audit.Count == 0 ? "(暂无审计记录)" : string.Join('\n', audit);

            if (!IsAdministrator)
            {
                StatusText = "当前不是管理员：联网控制已置灰。请以管理员身份重新启动 NetMonitor。";
            }
            else if (string.IsNullOrEmpty(StatusText))
            {
                StatusText = "规则由 Windows Firewall 实际执行，可用 netsh advfirewall firewall show rule name=NetMonitor-* 验证。";
            }
        });
    }
}

/// <summary>进程下拉列表的一行。</summary>
public sealed class ControlProcessRow : ViewModelBase
{
    private ProcessSnapshot _model;

    public ControlProcessRow(ProcessSnapshot model)
    {
        _model = model;
    }

    public string DisplayName => _model.DisplayName;

    public string ImagePath => _model.ImagePath ?? string.Empty;

    public int Pid => _model.Key.Pid;

    public string SpeedText => ByteSizeFormatter.FormatRate(
        _model.UploadBytesPerSecond + _model.DownloadBytesPerSecond);

    public void Update(ProcessSnapshot model)
    {
        _model = model;
        OnPropertyChanged(nameof(SpeedText));
    }

    public override string ToString() => $"{DisplayName} ({Pid})";
}
