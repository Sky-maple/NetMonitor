using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.Input;
using NetMonitor.App.Services;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Accounting;
using NetMonitor.Core.Models;

namespace NetMonitor.App.ViewModels;

/// <summary>软件筛选维度（NetLimiter 风格的分组视图）。</summary>
public enum AppFilterMode
{
    All,
    System,
    User,
    Unknown,
}

/// <summary>
/// 网络管理页：按<b>软件</b>（同路径多 PID 合并）批量禁网 / 限速 / 恢复。
/// <para>
/// 交互参照 NetLimiter：分类筛选 + 搜索 + 多选 + 批量操作 + 上下行独立预设。
/// 所有改变系统状态的动作必须二次确认，且逐条报告失败。
/// 关键系统进程（svchost/csrss 等）禁止控制，避免误操作导致断网。
/// </para>
/// </summary>
public sealed class NetworkControlViewModel : ViewModelBase
{
    private readonly IControlManager _manager;
    private readonly IControlRuleStore _store;
    private readonly IConfirmationService _confirmation;
    private readonly ISnapshotSource _source;
    private readonly Dictionary<string, ControlAppRow> _rows = new(StringComparer.OrdinalIgnoreCase);

    private string _searchText = string.Empty;
    private AppFilterMode _filterMode = AppFilterMode.All;
    private bool _showOnlyConfigured;
    private bool _hideCritical = true;
    private string _uploadPreset = "1 MB/s";
    private string _downloadPreset = "5 MB/s";
    private bool _limitUpload = true;
    private bool _limitDownload = true;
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

        Rows = new ObservableCollection<ControlAppRow>();
        View = (ListCollectionView)CollectionViewSource.GetDefaultView(Rows);
        View.Filter = FilterRow;

        Rules = new ObservableCollection<ControlRule>();

        BlockSelectedCommand = new RelayCommand(BlockSelected, CanControlSelected);
        LimitSelectedCommand = new RelayCommand(LimitSelected, CanControlSelected);
        RestoreSelectedCommand = new RelayCommand(RestoreSelected, CanRestoreSelected);
        SelectAllCommand = new RelayCommand(SelectAll);
        SelectNoneCommand = new RelayCommand(SelectNone);
        RestoreRuleCommand = new RelayCommand<ControlRule>(RestoreOne);
        RefreshCommand = new RelayCommand(RefreshAll);

        UploadPresets = SpeedPresets.All;
        DownloadPresets = SpeedPresets.All;

        source.SnapshotReady += OnSnapshotReady;
        RefreshAll();
    }

    public ObservableCollection<ControlAppRow> Rows { get; }

    /// <summary>筛选后的软件视图，交给 DataGrid 绑定。</summary>
    public ListCollectionView View { get; }

    public ObservableCollection<ControlRule> Rules { get; }

    public IReadOnlyList<SpeedPreset> UploadPresets { get; }

    public IReadOnlyList<SpeedPreset> DownloadPresets { get; }

    public RelayCommand BlockSelectedCommand { get; }

    public RelayCommand LimitSelectedCommand { get; }

    public RelayCommand RestoreSelectedCommand { get; }

    public RelayCommand SelectAllCommand { get; }

    public RelayCommand SelectNoneCommand { get; }

    public RelayCommand<ControlRule> RestoreRuleCommand { get; }

    public RelayCommand RefreshCommand { get; }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value.Trim()))
            {
                View.Refresh();
            }
        }
    }

    public AppFilterMode FilterMode
    {
        get => _filterMode;
        set
        {
            if (SetProperty(ref _filterMode, value))
            {
                View.Refresh();
            }
        }
    }

    public bool ShowOnlyConfigured
    {
        get => _showOnlyConfigured;
        set
        {
            if (SetProperty(ref _showOnlyConfigured, value))
            {
                View.Refresh();
            }
        }
    }

    public bool HideCritical
    {
        get => _hideCritical;
        set
        {
            if (SetProperty(ref _hideCritical, value))
            {
                View.Refresh();
            }
        }
    }

    public string UploadPreset
    {
        get => _uploadPreset;
        set => SetProperty(ref _uploadPreset, value);
    }

    public string DownloadPreset
    {
        get => _downloadPreset;
        set => SetProperty(ref _downloadPreset, value);
    }

    public bool LimitUpload
    {
        get => _limitUpload;
        set => SetProperty(ref _limitUpload, value);
    }

    public bool LimitDownload
    {
        get => _limitDownload;
        set => SetProperty(ref _limitDownload, value);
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

    /// <summary>当前可见且可控制的软件数（用于"全选 N 项"提示）。</summary>
    public int VisibleCount => View.Cast<ControlAppRow>().Count();

    /// <summary>已勾选的软件数。</summary>
    public int SelectedCount => Rows.Count(r => r.IsSelected && r.CanControl);

    public string SelectionSummary => $"已选 {SelectedCount} / {VisibleCount} 个软件";

    private void OnSnapshotReady(object? sender, MonitorSnapshot snapshot)
        => OnUiThread(() => ApplyGroups(snapshot));

    private void ApplyGroups(MonitorSnapshot snapshot)
    {
        IReadOnlyList<AppGroup> groups = AppGrouper.Build(snapshot.Processes);
        Dictionary<string, ControlRule> rules = _manager.Rules
            .Where(r => r.AppPath.Length > 0)
            .GroupBy(r => r.AppPath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (AppGroup group in groups)
        {
            seen.Add(group.ImagePath);
            rules.TryGetValue(group.ImagePath, out ControlRule? rule);

            if (_rows.TryGetValue(group.ImagePath, out ControlAppRow? existing))
            {
                existing.Update(group, rule);
            }
            else
            {
                var row = new ControlAppRow(group, OnRowSelectionChanged);
                row.Update(group, rule);
                _rows[group.ImagePath] = row;
                Rows.Add(row);
            }
        }

        if (Rows.Count != seen.Count)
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
                    if (_rows.Remove(key, out ControlAppRow? row))
                    {
                        Rows.Remove(row);
                    }
                }
            }
        }

        View.Refresh();
        OnPropertyChanged(nameof(VisibleCount));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectionSummary));
    }

    private bool FilterRow(object? obj)
    {
        if (obj is not ControlAppRow row)
        {
            return false;
        }

        if (_hideCritical && row.IsCritical)
        {
            return false;
        }

        if (_filterMode != AppFilterMode.All && !MatchesCategory(row.Category, _filterMode))
        {
            return false;
        }

        if (_showOnlyConfigured && !row.HasRule)
        {
            return false;
        }

        return row.Matches(_searchText);
    }

    private static bool MatchesCategory(AppCategory category, AppFilterMode mode) => mode switch
    {
        AppFilterMode.System => category == AppCategory.System,
        AppFilterMode.User => category == AppCategory.User,
        AppFilterMode.Unknown => category == AppCategory.Unknown,
        _ => true,
    };

    /// <summary>行勾选变化时调用，刷新命令可执行状态与计数。</summary>
    internal void OnRowSelectionChanged() => NotifySelectionChanged();

    private bool CanControlSelected() => IsAdministrator && SelectedCount > 0;

    private bool CanRestoreSelected()
        => IsAdministrator && SelectedCount > 0 && Rows.Any(r => r.IsSelected && r.HasRule);

    private List<ControlAppRow> SelectedRows()
        => Rows.Where(r => r.IsSelected && r.CanControl).ToList();

    private void BlockSelected()
    {
        List<ControlAppRow> selected = SelectedRows();
        if (selected.Count == 0)
        {
            return;
        }

        string list = string.Join('\n', selected.Take(12).Select(r => $"  · {r.DisplayName}"));
        if (selected.Count > 12)
        {
            list += $"\n  … 另有 {selected.Count - 12} 个";
        }

        bool confirmed = _confirmation.Confirm(
            "批量禁止联网",
            $"将创建 Windows Firewall 规则，禁止以下 {selected.Count} 个软件联网：\n\n{list}\n\n" +
            "规则可随时在下方列表一键恢复。是否继续？",
            dangerous: true);

        if (!confirmed)
        {
            StatusText = "已取消批量禁网。";
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var rules = selected.Select(r => new ControlRule(
            r.ImagePath,
            r.DisplayName,
            ControlMode.Blocked,
            0,
            now,
            Reason,
            true)).ToArray();

        ExecuteBatch(rules, null, "禁网");
    }

    private void LimitSelected()
    {
        List<ControlAppRow> selected = SelectedRows();
        if (selected.Count == 0)
        {
            return;
        }

        long up = _limitUpload ? SpeedPresets.BytesPerSecondOf(_uploadPreset) : 0;
        long down = _limitDownload ? SpeedPresets.BytesPerSecondOf(_downloadPreset) : 0;
        if (up <= 0 && down <= 0)
        {
            StatusText = "请至少勾选上行或下行限速。";
            return;
        }

        string list = string.Join('\n', selected.Take(12).Select(r => $"  · {r.DisplayName}"));
        if (selected.Count > 12)
        {
            list += $"\n  … 另有 {selected.Count - 12} 个";
        }

        bool confirmed = _confirmation.Confirm(
            "批量设置流量上限",
            $"将对以下 {selected.Count} 个软件启用粗粒度限速：\n\n{list}\n\n" +
            $"上行：{(_limitUpload ? _uploadPreset : "不限")}\n" +
            $"下行：{(_limitDownload ? _downloadPreset : "不限")}\n\n" +
            "实现：每秒测速，超限短暂启用防火墙阻断，随后放开探测。\n" +
            "这不是平滑整形，会出现秒级锯齿；平滑限速需要 WFP 内核驱动。\n\n是否继续？",
            dangerous: false);

        if (!confirmed)
        {
            StatusText = "已取消批量限速。";
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var rules = selected.Select(r => new ControlRule(
            r.ImagePath,
            r.DisplayName,
            ControlMode.Throttled,
            0,
            now,
            Reason,
            false,
            up,
            down)).ToArray();

        ExecuteBatch(rules, null, "限速");
    }

    private void RestoreSelected()
    {
        List<ControlAppRow> selected = SelectedRows().Where(r => r.HasRule).ToList();
        if (selected.Count == 0)
        {
            return;
        }

        bool confirmed = _confirmation.Confirm(
            "批量恢复联网",
            $"将删除以下 {selected.Count} 个软件的 NetMonitor 防火墙规则，恢复其正常联网：\n\n" +
            string.Join('\n', selected.Take(12).Select(r => $"  · {r.DisplayName}")) +
            (selected.Count > 12 ? $"\n  … 另有 {selected.Count - 12} 个" : string.Empty) +
            "\n\n是否继续？",
            dangerous: false);

        if (!confirmed)
        {
            StatusText = "已取消批量恢复。";
            return;
        }

        ExecuteBatch(null, selected.Select(r => r.ImagePath).ToArray(), "恢复联网");
    }

    private void RestoreOne(ControlRule? rule)
    {
        if (rule is null)
        {
            return;
        }

        bool confirmed = _confirmation.Confirm(
            "确认恢复联网",
            $"将删除 {rule.DisplayName} 的 NetMonitor 防火墙规则，恢复其正常联网。\n\n是否继续？",
            dangerous: false);

        if (!confirmed)
        {
            return;
        }

        ExecuteBatch(null, new[] { rule.AppPath }, "恢复联网");
    }

    private void ExecuteBatch(IReadOnlyList<ControlRule>? rules, IReadOnlyList<string>? paths, string actionName)
    {
        try
        {
            IReadOnlyList<ControlResult> results = rules is not null
                ? _manager.ApplyBatch(rules)
                : _manager.RemoveBatch(paths ?? Array.Empty<string>());

            int ok = results.Count(r => r.Success);
            int failed = results.Count - ok;
            StatusText = failed == 0
                ? $"批量{actionName}完成：{ok} 个软件已生效。"
                : $"批量{actionName}部分失败：成功 {ok}，失败 {failed}。" +
                  string.Join("；", results.Where(r => !r.Success).Take(3).Select(r => $"{r.AppPath}: {r.Message}"));
        }
        catch (Exception ex)
        {
            StatusText = $"批量{actionName}失败：{ex.Message}";
        }
        finally
        {
            RefreshAll();
        }
    }

    private void SelectAll()
    {
        foreach (ControlAppRow row in View.Cast<ControlAppRow>())
        {
            if (row.CanControl)
            {
                row.IsSelected = true;
            }
        }

        NotifySelectionChanged();
    }

    private void SelectNone()
    {
        foreach (ControlAppRow row in Rows)
        {
            row.IsSelected = false;
        }

        NotifySelectionChanged();
    }

    private void NotifySelectionChanged()
    {
        BlockSelectedCommand.NotifyCanExecuteChanged();
        LimitSelectedCommand.NotifyCanExecuteChanged();
        RestoreSelectedCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectionSummary));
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

            var audit = _store.GetAudit(40);
            AuditText = audit.Count == 0 ? "(暂无审计记录)" : string.Join('\n', audit);

            if (!IsAdministrator)
            {
                StatusText = "当前不是管理员：联网控制已置灰。请以管理员身份重新启动 NetMonitor。";
            }

            View.Refresh();
            OnPropertyChanged(nameof(VisibleCount));
        });
    }
}
