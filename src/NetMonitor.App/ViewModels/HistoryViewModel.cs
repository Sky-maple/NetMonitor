using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Formatting;
using SkiaSharp;

namespace NetMonitor.App.ViewModels;

/// <summary>
/// 历史统计页：所有数字都来自 <see cref="IHistoryReader"/> 的 SQL 聚合，
/// ViewModel 不做任何"自己累加估算"的事——那会和历史事实表口径分叉。
/// </summary>
public sealed class HistoryViewModel : ViewModelBase
{
    private static readonly SKColor UpColor = new(0xFF, 0x5C, 0x5C);
    private static readonly SKColor DownColor = new(0x35, 0xD0, 0x7F);
    private static readonly SKColor GridColor = new(0x25, 0x2D, 0x39);
    private static readonly SKColor LabelColor = new(0x8A, 0x94, 0xA3);

    private readonly IHistoryReader _reader;
    private readonly ObservableCollection<double> _upPoints = new();
    private readonly ObservableCollection<double> _downPoints = new();
    private readonly ObservableCollection<string> _labels = new();

    private int _rangeDays = 1;
    private HistoryGranularity _granularity = HistoryGranularity.Hour;
    private HistoryRankRow? _selectedRank;
    private string _summaryText = "尚未加载";
    private string _statusText = string.Empty;
    private bool _isBusy;
    private bool _hasData;

    public HistoryViewModel(IHistoryReader reader)
    {
        _reader = reader;

        Series = new ISeries[]
        {
            new LineSeries<double>
            {
                Name = "上传",
                Values = _upPoints,
                GeometrySize = 0,
                LineSmoothness = 0.2,
                Stroke = new SolidColorPaint(UpColor) { StrokeThickness = 2 },
                Fill = new SolidColorPaint(new SKColor(0xFF, 0x5C, 0x5C, 0x20)),
                AnimationsSpeed = TimeSpan.Zero,
            },
            new LineSeries<double>
            {
                Name = "下载",
                Values = _downPoints,
                GeometrySize = 0,
                LineSmoothness = 0.2,
                Stroke = new SolidColorPaint(DownColor) { StrokeThickness = 2 },
                Fill = new SolidColorPaint(new SKColor(0x35, 0xD0, 0x7F, 0x20)),
                AnimationsSpeed = TimeSpan.Zero,
            },
        };

        XAxes = new[] { new Axis { Labels = _labels, LabelsPaint = new SolidColorPaint(LabelColor), TextSize = 10 } };
        YAxes = new[]
        {
            new Axis
            {
                MinLimit = 0,
                TextSize = 11,
                LabelsPaint = new SolidColorPaint(LabelColor),
                SeparatorsPaint = new SolidColorPaint(GridColor) { StrokeThickness = 1 },
                Labeler = FormatAxis,
            },
        };

        Ranking = new ObservableCollection<HistoryRankRow>();
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);

        _ = RefreshAsync();
    }

    public ISeries[] Series { get; }

    public Axis[] XAxes { get; }

    public Axis[] YAxes { get; }

    public ObservableCollection<HistoryRankRow> Ranking { get; }

    public AsyncRelayCommand RefreshCommand { get; }

    public int RangeDays
    {
        get => _rangeDays;
        set
        {
            if (SetProperty(ref _rangeDays, Math.Clamp(value, 1, 365)))
            {
                _ = RefreshAsync();
            }
        }
    }

    public HistoryGranularity Granularity
    {
        get => _granularity;
        set
        {
            if (SetProperty(ref _granularity, value))
            {
                _ = RefreshAsync();
            }
        }
    }

    public HistoryRankRow? SelectedRank
    {
        get => _selectedRank;
        set
        {
            if (SetProperty(ref _selectedRank, value))
            {
                _ = RefreshAsync();
            }
        }
    }

    public string SummaryText
    {
        get => _summaryText;
        private set => SetProperty(ref _summaryText, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public bool HasData
    {
        get => _hasData;
        private set => SetProperty(ref _hasData, value);
    }

    private async Task RefreshAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        StatusText = "正在查询历史数据…";

        int days = _rangeDays;
        HistoryGranularity granularity = _granularity;
        string? procKey = _selectedRank?.ProcKey;
        TimeSpan offset = TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.Now);

        try
        {
            var data = await Task.Run(() =>
            {
                DateTimeOffset to = DateTimeOffset.UtcNow;
                DateTimeOffset from = to.AddDays(-days);
                var buckets = _reader.GetBuckets(from, to, granularity, offset, procKey);
                var total = _reader.GetTotal(from, to, procKey);
                var ranking = procKey is null ? _reader.GetRanking(from, to, 20) : Array.Empty<HistoryRankRow>();
                return (buckets, total, ranking);
            }).ConfigureAwait(true);

            _upPoints.Clear();
            _downPoints.Clear();
            _labels.Clear();

            foreach (HistoryBucket bucket in data.buckets)
            {
                _upPoints.Add(bucket.UpBytes);
                _downPoints.Add(bucket.DownBytes);
                DateTimeOffset local = bucket.StartUtc.ToOffset(offset);
                _labels.Add(granularity switch
                {
                    HistoryGranularity.Hour => local.ToString("MM/dd HH:mm"),
                    HistoryGranularity.Day => local.ToString("MM/dd"),
                    _ => local.ToString("yyyy/MM/dd"),
                });
            }

            if (procKey is null)
            {
                Ranking.Clear();
                foreach (HistoryRankRow row in data.ranking)
                {
                    Ranking.Add(row);
                }
            }

            long upTotal = data.total.UpBytes;
            long downTotal = data.total.DownBytes;
            string scope = string.IsNullOrEmpty(_selectedRank?.DisplayName) ? "全部进程" : _selectedRank.DisplayName;

            SummaryText = $"范围：最近 {days} 天 · {scope} · 合计 ↑{ByteSizeFormatter.FormatBytes(upTotal)} " +
                          $"↓{ByteSizeFormatter.FormatBytes(downTotal)} · {data.buckets.Count} 个时间桶";

            HasData = data.buckets.Count > 0;
            StatusText = HasData
                ? "数据来自 SQLite traffic_hourly 事实表；历史口径与实时首页一致，均为 L1 网卡层"
                : "该时间段还没有历史数据。历史从程序启动后按分钟落库，首次运行需要等待数据积累。";
        }
        catch (Exception ex)
        {
            StatusText = "历史查询失败：" + ex.Message;
            HasData = false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string FormatAxis(double value)
    {
        if (value <= 0d)
        {
            return "0";
        }

        if (value >= 1024d * 1024d * 1024d)
        {
            return $"{value / (1024d * 1024d * 1024d):0.#}G";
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
}
