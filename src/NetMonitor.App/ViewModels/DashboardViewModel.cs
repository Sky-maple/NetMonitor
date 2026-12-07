using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using NetMonitor.Core.Alerting;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Formatting;
using NetMonitor.Core.Models;
using SkiaSharp;

namespace NetMonitor.App.ViewModels;

/// <summary>
/// 首页：全局实时流量。
/// <para>
/// 只消费 <see cref="MonitorSnapshot"/>，不碰任何采集器。速率/累计的"数字"全部来自快照，
/// 这里只负责格式化与曲线滚动——这样 UI 不可能"算出"跟采集口径不一致的数。
/// </para>
/// </summary>
public sealed class DashboardViewModel : ViewModelBase
{
    private const int ChartPointCount = 60;

    private static readonly SKColor UpColor = new(0xFF, 0x5C, 0x5C);
    private static readonly SKColor DownColor = new(0x35, 0xD0, 0x7F);
    private static readonly SKColor GridColor = new(0x25, 0x2D, 0x39);
    private static readonly SKColor LabelColor = new(0x8A, 0x94, 0xA3);

    private readonly ObservableCollection<double> _uploadPoints;
    private readonly ObservableCollection<double> _downloadPoints;

    private string _uploadSpeedText = "0 B/s";
    private string _downloadSpeedText = "0 B/s";
    private string _uploadTodayText = "0 B";
    private string _downloadTodayText = "0 B";
    private string _connectionCountText = "0";
    private string _activeAdapterText = "—";
    private string _activeProcessText = "—";
    private string _statusText = "正在连接采集引擎…";
    private bool _isDegraded;
    private double _lastUploadRate;
    private double _lastDownloadRate;

    public DashboardViewModel(ISnapshotSource source, AlertService alerts)
    {
        RecentAlerts = new ObservableCollection<AlertEvent>(alerts.History.Take(5));
        ClearAlertsCommand = new RelayCommand(() =>
        {
            RecentAlerts.Clear();
            AlertSummaryText = "暂无告警";
        });
        alerts.AlertRaised += (_, alert) => OnUiThread(() =>
        {
            RecentAlerts.Insert(0, alert);
            while (RecentAlerts.Count > 5)
            {
                RecentAlerts.RemoveAt(RecentAlerts.Count - 1);
            }

            AlertSummaryText = $"最近告警：{alert.Title} · {alert.Detail}";
        });

        _uploadPoints = new ObservableCollection<double>(Repeat(0d, ChartPointCount));
        _downloadPoints = new ObservableCollection<double>(Repeat(0d, ChartPointCount));

        Series = new ISeries[]
        {
            new LineSeries<double>
            {
                Name = "上传",
                Values = _uploadPoints,
                GeometrySize = 0,
                LineSmoothness = 0.4,
                Stroke = new SolidColorPaint(UpColor) { StrokeThickness = 2 },
                Fill = new SolidColorPaint(new SKColor(0xFF, 0x5C, 0x5C, 0x24)),
                AnimationsSpeed = TimeSpan.Zero,
            },
            new LineSeries<double>
            {
                Name = "下载",
                Values = _downloadPoints,
                GeometrySize = 0,
                LineSmoothness = 0.4,
                Stroke = new SolidColorPaint(DownColor) { StrokeThickness = 2 },
                Fill = new SolidColorPaint(new SKColor(0x35, 0xD0, 0x7F, 0x24)),
                AnimationsSpeed = TimeSpan.Zero,
            },
        };

        XAxes = new[]
        {
            new Axis
            {
                // 横轴是"最近 60 秒"，具体刻度没有意义，直接隐藏文字
                LabelsPaint = new SolidColorPaint(SKColors.Transparent),
                SeparatorsPaint = null,
                TextSize = 1,
            },
        };

        YAxes = new[]
        {
            new Axis
            {
                MinLimit = 0,
                TextSize = 11,
                LabelsPaint = new SolidColorPaint(LabelColor),
                SeparatorsPaint = new SolidColorPaint(GridColor) { StrokeThickness = 1 },
                Labeler = FormatAxisSpeed,
            },
        };

        Adapters = new ObservableCollection<AdapterRow>();

        source.SnapshotReady += OnSnapshotReady;
    }

    /// <summary>最近告警（最多 5 条）。阈值、新软件联网、未知进程三类。</summary>
    public ObservableCollection<AlertEvent> RecentAlerts { get; }

    public RelayCommand ClearAlertsCommand { get; }

    private string _alertSummaryText = "暂无告警";

    public string AlertSummaryText
    {
        get => _alertSummaryText;
        private set => SetProperty(ref _alertSummaryText, value);
    }

    public ISeries[] Series { get; }

    public Axis[] XAxes { get; }

    public Axis[] YAxes { get; }

    /// <summary>网卡明细（已排除过滤层接口与回环）。</summary>
    public ObservableCollection<AdapterRow> Adapters { get; }

    public string UploadSpeedText
    {
        get => _uploadSpeedText;
        private set => SetProperty(ref _uploadSpeedText, value);
    }

    public string DownloadSpeedText
    {
        get => _downloadSpeedText;
        private set => SetProperty(ref _downloadSpeedText, value);
    }

    public string UploadTodayText
    {
        get => _uploadTodayText;
        private set => SetProperty(ref _uploadTodayText, value);
    }

    public string DownloadTodayText
    {
        get => _downloadTodayText;
        private set => SetProperty(ref _downloadTodayText, value);
    }

    public string ConnectionCountText
    {
        get => _connectionCountText;
        private set => SetProperty(ref _connectionCountText, value);
    }

    public string ActiveAdapterText
    {
        get => _activeAdapterText;
        private set => SetProperty(ref _activeAdapterText, value);
    }

    /// <summary>当前流量最大的进程，作为首页的行车记录仪式提示。</summary>
    public string ActiveProcessText
    {
        get => _activeProcessText;
        private set => SetProperty(ref _activeProcessText, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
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
        _lastUploadRate = snapshot.UploadBytesPerSecond;
        _lastDownloadRate = snapshot.DownloadBytesPerSecond;

        UploadSpeedText = ByteSizeFormatter.FormatRate(snapshot.UploadBytesPerSecond);
        DownloadSpeedText = ByteSizeFormatter.FormatRate(snapshot.DownloadBytesPerSecond);
        UploadTodayText = ByteSizeFormatter.FormatBytes(snapshot.UploadBytesToday);
        DownloadTodayText = ByteSizeFormatter.FormatBytes(snapshot.DownloadBytesToday);
        ConnectionCountText = snapshot.ConnectionCount.ToString("N0");
        ActiveAdapterText = string.IsNullOrEmpty(snapshot.ActiveAdapterName) ? "—" : snapshot.ActiveAdapterName;

        PushPoint(_uploadPoints, snapshot.UploadBytesPerSecond);
        PushPoint(_downloadPoints, snapshot.DownloadBytesPerSecond);

        UpdateAdapters(snapshot);
        UpdateActiveProcess(snapshot);
        UpdateStatus(snapshot);
    }

    private static void PushPoint(ObservableCollection<double> points, double value)
    {
        if (points.Count >= ChartPointCount)
        {
            points.RemoveAt(0);
        }

        points.Add(value);
    }

    private void UpdateAdapters(MonitorSnapshot snapshot)
    {
        var included = snapshot.Adapters
            .Where(a => a.IsIncluded)
            .OrderByDescending(a => a.UploadBytesPerSecond + a.DownloadBytesPerSecond)
            .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        // 数量变化时整体重建，否则原地更新（避免每秒 clear+add 造成选中态闪烁）
        if (included.Count != Adapters.Count)
        {
            Adapters.Clear();
            foreach (AdapterSnapshot adapter in included)
            {
                Adapters.Add(AdapterRow.From(adapter));
            }

            return;
        }

        for (int i = 0; i < included.Count; i++)
        {
            Adapters[i] = AdapterRow.From(included[i]);
        }
    }

    private void UpdateActiveProcess(MonitorSnapshot snapshot)
    {
        ProcessSnapshot? top = null;
        double best = 0d;

        foreach (ProcessSnapshot process in snapshot.Processes)
        {
            double score = process.UploadBytesPerSecond + process.DownloadBytesPerSecond;
            if (score > best)
            {
                best = score;
                top = process;
            }
        }

        ActiveProcessText = top is null
            ? "无网络活动"
            : $"{top.DisplayName} · {ByteSizeFormatter.FormatRate(best)}";
    }

    private void UpdateStatus(MonitorSnapshot snapshot)
    {
        if (!snapshot.ProcessLevelAvailable)
        {
            IsDegraded = true;
            StatusText = snapshot.DegradedReason ?? "进程级采集不可用（ETW 未启动）";
            return;
        }

        if (snapshot.DroppedEvents > 0)
        {
            IsDegraded = true;
            StatusText = $"ETW 丢失了 {snapshot.DroppedEvents:N0} 个事件，进程级流量会偏低";
            return;
        }

        IsDegraded = false;
        StatusText = $"采集正常 · 上传 {ByteSizeFormatter.FormatRate(_lastUploadRate)} · " +
                     $"下载 {ByteSizeFormatter.FormatRate(_lastDownloadRate)} · " +
                     $"{snapshot.Elapsed.TotalMilliseconds:0} ms/tick";
    }

    private static string FormatAxisSpeed(double value)
    {
        if (value <= 0d)
        {
            return "0";
        }

        if (value >= 1024d * 1024d)
        {
            return $"{value / (1024d * 1024d):0.#}M";
        }

        if (value >= 1024d)
        {
            return $"{value / 1024d:0.#}K";
        }

        return value.ToString("0");
    }

    private static IEnumerable<double> Repeat(double value, int count)
    {
        for (int i = 0; i < count; i++)
        {
            yield return value;
        }
    }
}

/// <summary>网卡明细行。每秒重建，所以做成不可变记录，不需要属性通知。</summary>
public sealed record AdapterRow(string Name, string Detail, string UploadText, string DownloadText, string StateText)
{
    public static AdapterRow From(AdapterSnapshot adapter) => new(
        string.IsNullOrEmpty(adapter.Name) ? "(未命名网卡)" : adapter.Name,
        adapter.Description,
        ByteSizeFormatter.FormatRate(adapter.UploadBytesPerSecond),
        ByteSizeFormatter.FormatRate(adapter.DownloadBytesPerSecond),
        adapter.IsUp ? $"{FormatLink(adapter.LinkSpeed)} 已连接" : "已断开");

    private static string FormatLink(ulong bitsPerSecond)
    {
        if (bitsPerSecond == 0)
        {
            return "—";
        }

        double mbps = bitsPerSecond / 1_000_000d;
        return mbps >= 1000d ? $"{mbps / 1000d:0.#} Gbps" : $"{mbps:0} Mbps";
    }
}
