using NetMonitor.Core.Formatting;
using NetMonitor.Core.Models;

namespace NetMonitor.App.ViewModels;

/// <summary>连接表格的一行。每次快照原地更新，保持排序与选中位置稳定。</summary>
public sealed class ConnectionRowViewModel : ViewModelBase
{
    private ConnectionSnapshot _model;

    public ConnectionRowViewModel(ConnectionSnapshot model)
    {
        _model = model;
    }

    public string ProtocolText => _model.ProtocolText;

    public string State => _model.State;

    public string LocalEndpoint => $"{_model.LocalAddress}:{_model.LocalPort}";

    public string RemoteEndpoint => $"{_model.RemoteAddress}:{_model.RemotePort}";

    public string ProcessText => _model.ProcessDisplayName ?? _model.ProcessName ?? $"PID {_model.OwningPid}";

    public int Pid => _model.OwningPid;

    public string UploadText => ByteSizeFormatter.FormatBytes(_model.UploadBytesEstimated);

    public string DownloadText => ByteSizeFormatter.FormatBytes(_model.DownloadBytesEstimated);

    public string TotalText => ByteSizeFormatter.FormatBytes((long)_model.TotalBytesEstimated);

    public string AgeText
    {
        get
        {
            TimeSpan? age = _model.AgeUtc(DateTimeOffset.UtcNow);
            if (age is null)
            {
                return "—";
            }

            return age.Value.TotalDays >= 1
                ? $"{age.Value.TotalDays:0.0} 天"
                : $"{age.Value.TotalHours:0.0} 时";
        }
    }

    public bool HasByteEstimate => _model.HasByteEstimate;

    public long UploadBytes => _model.UploadBytesEstimated;

    public long DownloadBytes => _model.DownloadBytesEstimated;

    public long TotalBytes => (long)_model.TotalBytesEstimated;

    /// <summary>表格增量更新的身份键。端口会被复用，所以把 PID 与协议也带上。</summary>
    public static string BuildKey(ConnectionSnapshot m)
        => $"{m.ProtocolText}|{m.OwningPid}|{m.LocalAddress}:{m.LocalPort}|{m.RemoteAddress}:{m.RemotePort}";

    public TransportProtocol Protocol => _model.Protocol;

    public void Update(ConnectionSnapshot model)
    {
        _model = model;
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(UploadText));
        OnPropertyChanged(nameof(DownloadText));
        OnPropertyChanged(nameof(TotalText));
        OnPropertyChanged(nameof(AgeText));
        OnPropertyChanged(nameof(HasByteEstimate));
        OnPropertyChanged(nameof(UploadBytes));
        OnPropertyChanged(nameof(DownloadBytes));
        OnPropertyChanged(nameof(TotalBytes));
    }

    public bool Matches(string text)
        => _model.LocalAddress.ToString().Contains(text, StringComparison.OrdinalIgnoreCase)
           || _model.RemoteAddress.ToString().Contains(text, StringComparison.OrdinalIgnoreCase)
           || _model.LocalPort.ToString().Contains(text, StringComparison.OrdinalIgnoreCase)
           || _model.RemotePort.ToString().Contains(text, StringComparison.OrdinalIgnoreCase)
           || (_model.ProcessName?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)
           || (_model.ProcessDisplayName?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)
           || _model.OwningPid.ToString().Contains(text, StringComparison.OrdinalIgnoreCase);
}
