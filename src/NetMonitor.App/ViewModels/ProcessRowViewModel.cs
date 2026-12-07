using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using NetMonitor.Core.Formatting;
using NetMonitor.Core.Models;

namespace NetMonitor.App.ViewModels;

/// <summary>
/// 软件监控列表里的一行。生命周期跟随进程实例（PID + 创建时间），
/// 每秒原地更新而不是重建，这样排序、选中、滚动位置都不会被刷新打乱。
/// </summary>
public sealed class ProcessRowViewModel : ObservableObject
{
    private string _displayName;
    private string _imagePath;
    private string _uploadSpeedText = "0 B/s";
    private string _downloadSpeedText = "0 B/s";
    private string _uploadTotalText = "0 B";
    private string _downloadTotalText = "0 B";
    private string _firstOnlineText = "—";
    private string _statText = "—";
    private double _uploadBytesPerSecond;
    private double _downloadBytesPerSecond;
    private long _uploadBytes;
    private long _downloadBytes;
    private int _connectionCount;
    private bool _hasActivity;

    public ProcessRowViewModel(ProcessSnapshot snapshot, BitmapSource? icon)
    {
        Key = snapshot.Key;
        Pid = snapshot.Key.Pid;
        Name = snapshot.Name;
        IsSystem = snapshot.IsSystem;
        IsLowConfidence = snapshot.LowConfidence;
        Icon = icon;

        _displayName = snapshot.DisplayName;
        _imagePath = snapshot.ImagePath ?? string.Empty;

        Update(snapshot);
    }

    /// <summary>进程身份（PID + 创建时间）。用于把快照里的数据对应回这一行。</summary>
    public ProcessKey Key { get; }

    public int Pid { get; }

    /// <summary>进程名，例如 chrome.exe → chrome。</summary>
    public string Name { get; }

    public bool IsSystem { get; }

    /// <summary>身份是否低置信度（受保护进程/拿不到创建时间）。</summary>
    public bool IsLowConfidence { get; }

    public BitmapSource? Icon { get; }

    public string DisplayName
    {
        get => _displayName;
        private set => SetProperty(ref _displayName, value);
    }

    public string ImagePath
    {
        get => _imagePath;
        private set => SetProperty(ref _imagePath, value);
    }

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

    public string UploadTotalText
    {
        get => _uploadTotalText;
        private set => SetProperty(ref _uploadTotalText, value);
    }

    public string DownloadTotalText
    {
        get => _downloadTotalText;
        private set => SetProperty(ref _downloadTotalText, value);
    }

    /// <summary>首次联网时间。</summary>
    public string FirstOnlineText
    {
        get => _firstOnlineText;
        private set => SetProperty(ref _firstOnlineText, value);
    }

    /// <summary>进程启动时间 + 连接数，作为次要信息列。</summary>
    public string StatText
    {
        get => _statText;
        private set => SetProperty(ref _statText, value);
    }

    public int ConnectionCount
    {
        get => _connectionCount;
        private set => SetProperty(ref _connectionCount, value);
    }

    // 下面几个是"排序键"，与显示用字符串分开，保证按数值而不是按字面排序
    public double UploadBytesPerSecond
    {
        get => _uploadBytesPerSecond;
        private set => SetProperty(ref _uploadBytesPerSecond, value);
    }

    public double DownloadBytesPerSecond
    {
        get => _downloadBytesPerSecond;
        private set => SetProperty(ref _downloadBytesPerSecond, value);
    }

    public long UploadBytes
    {
        get => _uploadBytes;
        private set => SetProperty(ref _uploadBytes, value);
    }

    public long DownloadBytes
    {
        get => _downloadBytes;
        private set => SetProperty(ref _downloadBytes, value);
    }

    public long TotalBytes => _uploadBytes + _downloadBytes;

    public bool HasActivity
    {
        get => _hasActivity;
        private set => SetProperty(ref _hasActivity, value);
    }

    public void Update(ProcessSnapshot snapshot)
    {
        DisplayName = snapshot.DisplayName;

        if (ImagePath.Length == 0 && !string.IsNullOrEmpty(snapshot.ImagePath))
        {
            // 进程刚启动时可能还没解析出路径，后续刷新补上
            ImagePath = snapshot.ImagePath;
        }

        UploadBytesPerSecond = snapshot.UploadBytesPerSecond;
        DownloadBytesPerSecond = snapshot.DownloadBytesPerSecond;
        UploadBytes = snapshot.UploadBytes;
        DownloadBytes = snapshot.DownloadBytes;

        UploadSpeedText = ByteSizeFormatter.FormatRate(snapshot.UploadBytesPerSecond);
        DownloadSpeedText = ByteSizeFormatter.FormatRate(snapshot.DownloadBytesPerSecond);
        UploadTotalText = ByteSizeFormatter.FormatBytes(snapshot.UploadBytes);
        DownloadTotalText = ByteSizeFormatter.FormatBytes(snapshot.DownloadBytes);

        ConnectionCount = snapshot.ConnectionCount;
        HasActivity = snapshot.UploadBytes + snapshot.DownloadBytes > 0 || snapshot.ConnectionCount > 0;

        FirstOnlineText = snapshot.FirstOnlineAt is { } first
            ? first.ToLocalTime().ToString("HH:mm:ss")
            : "—";

        StatText = snapshot.StartTime is { } start
            ? $"{start.ToLocalTime():MM-dd HH:mm} · {snapshot.ConnectionCount} 连接"
            : $"启动时间未知 · {snapshot.ConnectionCount} 连接";

        OnPropertyChanged(nameof(TotalBytes));
    }

    /// <summary>搜索匹配：进程名 / 软件名 / 路径任一部分命中即可。</summary>
    public bool Matches(string term)
    {
        return Name.Contains(term, StringComparison.OrdinalIgnoreCase)
            || DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase)
            || ImagePath.Contains(term, StringComparison.OrdinalIgnoreCase);
    }
}
