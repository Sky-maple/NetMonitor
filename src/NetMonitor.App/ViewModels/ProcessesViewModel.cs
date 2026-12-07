using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using NetMonitor.App.Services;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Formatting;
using NetMonitor.Core.Models;

namespace NetMonitor.App.ViewModels;

/// <summary>软件监控页的排序维度。</summary>
public enum ProcessSortMode
{
    Download = 0,
    Upload = 1,
    Total = 2,
    Connections = 3,
}

/// <summary>
/// 软件监控页：全系统进程的流量排行。
/// <para>
/// 数据来自 <see cref="MonitorSnapshot.Processes"/>（已包含"活着但无流量"的进程），
/// 过滤与排序全部交给 <see cref="ICollectionView"/>，ViewModel 里不写任何 UI 逻辑。
/// </para>
/// </summary>
public sealed class ProcessesViewModel : ViewModelBase
{
    private readonly ISnapshotSource _source;
    private readonly IconCache _icons;
    private readonly Dictionary<ProcessKey, ProcessRowViewModel> _rows = new();

    private string _searchText = string.Empty;
    private bool _showOnlyActive;
    private bool _hideSystemProcesses;
    private ProcessSortMode _sortMode = ProcessSortMode.Download;
    private string _summaryText = "等待数据…";
    private string _degradedText = string.Empty;
    private bool _isDegraded;

    public ProcessesViewModel(ISnapshotSource source, IconCache icons)
    {
        _source = source;
        _icons = icons;

        Rows = new ObservableCollection<ProcessRowViewModel>();
        View = (ListCollectionView)CollectionViewSource.GetDefaultView(Rows);
        View.Filter = FilterRow;

        ApplySort();

        source.SnapshotReady += OnSnapshotReady;
    }

    public ObservableCollection<ProcessRowViewModel> Rows { get; }

    /// <summary>排序 + 过滤后的视图，交给 DataGrid 绑定。</summary>
    public ListCollectionView View { get; }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                View.Refresh();
                UpdateSummary();
            }
        }
    }

    /// <summary>只显示有网络活动的进程（累计流量或连接数非 0）。</summary>
    public bool ShowOnlyActive
    {
        get => _showOnlyActive;
        set
        {
            if (SetProperty(ref _showOnlyActive, value))
            {
                View.Refresh();
                UpdateSummary();
            }
        }
    }

    /// <summary>隐藏系统进程（System32 下的服务和驱动宿主）。</summary>
    public bool HideSystemProcesses
    {
        get => _hideSystemProcesses;
        set
        {
            if (SetProperty(ref _hideSystemProcesses, value))
            {
                View.Refresh();
                UpdateSummary();
            }
        }
    }

    public ProcessSortMode SortMode
    {
        get => _sortMode;
        set
        {
            if (SetProperty(ref _sortMode, value))
            {
                ApplySort();
            }
        }
    }

    public string SummaryText
    {
        get => _summaryText;
        private set => SetProperty(ref _summaryText, value);
    }

    public string DegradedText
    {
        get => _degradedText;
        private set => SetProperty(ref _degradedText, value);
    }

    public bool IsDegraded
    {
        get => _isDegraded;
        private set => SetProperty(ref _isDegraded, value);
    }

    private void OnSnapshotReady(object? sender, MonitorSnapshot snapshot)
        => OnUiThread(() => Apply(snapshot));

    private void Apply(MonitorSnapshot snapshot)
    {
        int unchanged = 0;

        foreach (ProcessSnapshot process in snapshot.Processes)
        {
            if (_rows.TryGetValue(process.Key, out ProcessRowViewModel? existing))
            {
                existing.Update(process);
                unchanged++;
                continue;
            }

            var row = new ProcessRowViewModel(process, _icons.Get(process.ImagePath));
            _rows[process.Key] = row;
            Rows.Add(row);
        }

        if (unchanged != snapshot.Processes.Count)
        {
            RemoveStale(snapshot.Processes);
        }

        UpdateDegraded(snapshot);
        UpdateSummary();
    }

    private void RemoveStale(IReadOnlyList<ProcessSnapshot> processes)
    {
        var alive = new HashSet<ProcessKey>(processes.Count);
        foreach (ProcessSnapshot process in processes)
        {
            alive.Add(process.Key);
        }

        List<ProcessKey>? dead = null;
        foreach (ProcessKey key in _rows.Keys)
        {
            if (!alive.Contains(key))
            {
                (dead ??= new List<ProcessKey>()).Add(key);
            }
        }

        if (dead is null)
        {
            return;
        }

        foreach (ProcessKey key in dead)
        {
            if (_rows.Remove(key, out ProcessRowViewModel? row))
            {
                Rows.Remove(row);
            }
        }
    }

    private void UpdateDegraded(MonitorSnapshot snapshot)
    {
        if (!snapshot.ProcessLevelAvailable)
        {
            IsDegraded = true;
            DegradedText = snapshot.DegradedReason ?? "进程级采集不可用，这里的速率不可信";
            return;
        }

        if (snapshot.DroppedEvents > 0)
        {
            IsDegraded = true;
            DegradedText = $"ETW 丢失 {snapshot.DroppedEvents:N0} 个事件，统计偏低";
            return;
        }

        IsDegraded = false;
        DegradedText = string.Empty;
    }

    private void UpdateSummary()
    {
        int visible = 0;
        foreach (object _ in View)
        {
            visible++;
        }

        int active = 0;
        long totalDown = 0;
        long totalUp = 0;

        foreach (ProcessRowViewModel row in Rows)
        {
            if (row.HasActivity)
            {
                active++;
            }

            totalDown += row.DownloadBytes;
            totalUp += row.UploadBytes;
        }

        SummaryText = $"共 {Rows.Count} 个进程 · 有网络活动 {active} 个 · 当前显示 {visible} 个 · " +
                      $"累计 ↑{ByteSizeFormatter.FormatBytes(totalUp)} ↓{ByteSizeFormatter.FormatBytes(totalDown)}";
    }

    private void ApplySort()
    {
        string property = _sortMode switch
        {
            ProcessSortMode.Upload => nameof(ProcessRowViewModel.UploadBytesPerSecond),
            ProcessSortMode.Total => nameof(ProcessRowViewModel.TotalBytes),
            ProcessSortMode.Connections => nameof(ProcessRowViewModel.ConnectionCount),
            _ => nameof(ProcessRowViewModel.DownloadBytesPerSecond),
        };

        View.SortDescriptions.Clear();
        View.SortDescriptions.Add(new SortDescription(property, ListSortDirection.Descending));
    }

    private bool FilterRow(object item)
    {
        if (item is not ProcessRowViewModel row)
        {
            return false;
        }

        if (_hideSystemProcesses && row.IsSystem)
        {
            return false;
        }

        if (_showOnlyActive && !row.HasActivity)
        {
            return false;
        }

        return _searchText.Length == 0 || row.Matches(_searchText);
    }
}
