using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Formatting;
using NetMonitor.Core.Models;

namespace NetMonitor.App.ViewModels;

public enum ConnectionProtocolFilter
{
    All,
    Tcp,
    Udp,
}

public enum ConnectionSortMode
{
    TotalBytes,
    Upload,
    Download,
    Process,
}

/// <summary>
/// 网络连接页：展示 IP Helper 的 L3 快照 + ETW 估算字节。
/// <para>
/// 这一页刻意把"估算"写在标题旁和每一行上——把估算值伪装成精确值是不可接受的。
/// </para>
/// </summary>
public sealed class ConnectionsViewModel : ViewModelBase
{
    private readonly ISnapshotSource _source;
    private readonly Dictionary<string, ConnectionRowViewModel> _rows = new(StringComparer.Ordinal);

    private string _searchText = string.Empty;
    private ConnectionProtocolFilter _protocolFilter;
    private ConnectionSortMode _sortMode = ConnectionSortMode.TotalBytes;
    private bool _hideWithoutBytes;
    private string _summaryText = "等待数据…";
    private bool _hasSnapshot;

    public ConnectionsViewModel(ISnapshotSource source)
    {
        _source = source;

        Rows = new ObservableCollection<ConnectionRowViewModel>();
        View = (ListCollectionView)CollectionViewSource.GetDefaultView(Rows);
        View.Filter = FilterRow;
        ApplySort();

        source.SnapshotReady += OnSnapshotReady;
    }

    public ObservableCollection<ConnectionRowViewModel> Rows { get; }

    public ListCollectionView View { get; }

    /// <summary>必须让用户看到的口径声明，不能藏在帮助里。</summary>
    public string EstimateNotice { get; } =
        "字节数为估算：Windows 没有按连接的字节计数器，这里用 ETW 事件的五元组与连接表匹配后聚合。" +
        "UDP 无连接、事件与快照存在时间差，因此数值仅作参考，不能与首页网卡总量对账。";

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

    public ConnectionProtocolFilter ProtocolFilter
    {
        get => _protocolFilter;
        set
        {
            if (SetProperty(ref _protocolFilter, value))
            {
                View.Refresh();
                UpdateSummary();
            }
        }
    }

    public ConnectionSortMode SortMode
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

    public bool HideWithoutBytes
    {
        get => _hideWithoutBytes;
        set
        {
            if (SetProperty(ref _hideWithoutBytes, value))
            {
                View.Refresh();
                UpdateSummary();
            }
        }
    }

    public string SummaryText
    {
        get => _summaryText;
        private set => SetProperty(ref _summaryText, value);
    }

    public bool HasSnapshot
    {
        get => _hasSnapshot;
        private set => SetProperty(ref _hasSnapshot, value);
    }

    private void OnSnapshotReady(object? sender, MonitorSnapshot snapshot)
        => OnUiThread(() => Apply(snapshot));

    private void Apply(MonitorSnapshot snapshot)
    {
        HasSnapshot = true;

        var seen = new HashSet<string>(snapshot.Connections.Count, StringComparer.Ordinal);

        foreach (ConnectionSnapshot connection in snapshot.Connections)
        {
            string key = ConnectionRowViewModel.BuildKey(connection);
            seen.Add(key);

            if (_rows.TryGetValue(key, out ConnectionRowViewModel? existing))
            {
                existing.Update(connection);
            }
            else
            {
                var row = new ConnectionRowViewModel(connection);
                _rows[key] = row;
                Rows.Add(row);
            }
        }

        if (_rows.Count != seen.Count)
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
                    if (_rows.Remove(key, out ConnectionRowViewModel? row))
                    {
                        Rows.Remove(row);
                    }
                }
            }
        }

        View.Refresh();
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        int visible = 0;
        foreach (object _ in View)
        {
            visible++;
        }

        int estimated = 0;
        long up = 0;
        long down = 0;

        foreach (ConnectionRowViewModel row in Rows)
        {
            up += row.UploadBytes;
            down += row.DownloadBytes;
            if (row.HasByteEstimate)
            {
                estimated++;
            }
        }

        SummaryText = $"共 {Rows.Count} 条连接 · 当前显示 {visible} 条 · 可估算 {estimated} 条 · " +
                      $"估算累计 ↑{ByteSizeFormatter.FormatBytes(up)} ↓{ByteSizeFormatter.FormatBytes(down)}";
    }

    private void ApplySort()
    {
        string property = _sortMode switch
        {
            ConnectionSortMode.Upload => nameof(ConnectionRowViewModel.UploadBytes),
            ConnectionSortMode.Download => nameof(ConnectionRowViewModel.DownloadBytes),
            ConnectionSortMode.Process => nameof(ConnectionRowViewModel.ProcessText),
            _ => nameof(ConnectionRowViewModel.TotalBytes),
        };

        View.SortDescriptions.Clear();
        View.SortDescriptions.Add(new SortDescription(property, ListSortDirection.Descending));
    }

    private bool FilterRow(object item)
    {
        if (item is not ConnectionRowViewModel row)
        {
            return false;
        }

        if (_hideWithoutBytes && !row.HasByteEstimate)
        {
            return false;
        }

        if (_protocolFilter != ConnectionProtocolFilter.All)
        {
            TransportProtocol wanted = _protocolFilter == ConnectionProtocolFilter.Tcp
                ? TransportProtocol.Tcp
                : TransportProtocol.Udp;
            if (row.Protocol != wanted)
            {
                return false;
            }
        }

        return _searchText.Length == 0 || row.Matches(_searchText);
    }
}
