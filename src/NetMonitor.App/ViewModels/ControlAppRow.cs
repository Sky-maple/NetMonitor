using CommunityToolkit.Mvvm.ComponentModel;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Formatting;
using NetMonitor.Core.Models;

namespace NetMonitor.App.ViewModels;

/// <summary>
/// 网络管理页的一行 = 一个"软件"（同路径多 PID 合并），支持多选。
/// </summary>
public sealed class ControlAppRow : ObservableObject
{
    private readonly Action? _onSelectionChanged;
    private bool _isSelected;
    private AppGroup _model;
    private string _ruleText = "未限制";
    private bool _hasRule;

    public ControlAppRow(AppGroup model, Action? onSelectionChanged = null)
    {
        _model = model;
        _onSelectionChanged = onSelectionChanged;
    }

    public string ImagePath => _model.ImagePath;

    public string DisplayName => _model.DisplayName;

    public string Name => _model.Name;

    public AppCategory Category => _model.Category;

    public string CategoryText => _model.CategoryText;

    public bool IsCritical => _model.IsCritical;

    public bool CanControl => !_model.IsCritical;

    public int InstanceCount => _model.InstanceCount;

    public string SpeedText => ByteSizeFormatter.FormatRate(
        _model.UploadBytesPerSecond + _model.DownloadBytesPerSecond);

    public string UpSpeedText => ByteSizeFormatter.FormatRate(_model.UploadBytesPerSecond);

    public string DownSpeedText => ByteSizeFormatter.FormatRate(_model.DownloadBytesPerSecond);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                _onSelectionChanged?.Invoke();
            }
        }
    }

    public string RuleText
    {
        get => _ruleText;
        set => SetProperty(ref _ruleText, value);
    }

    public bool HasRule
    {
        get => _hasRule;
        set => SetProperty(ref _hasRule, value);
    }

    public bool Matches(string term)
        => term.Length == 0
           || DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase)
           || Name.Contains(term, StringComparison.OrdinalIgnoreCase)
           || ImagePath.Contains(term, StringComparison.OrdinalIgnoreCase);

    public void Update(AppGroup model, ControlRule? rule)
    {
        _model = model;
        OnPropertyChanged(nameof(SpeedText));
        OnPropertyChanged(nameof(UpSpeedText));
        OnPropertyChanged(nameof(DownSpeedText));
        OnPropertyChanged(nameof(InstanceCount));

        HasRule = rule is not null;
        RuleText = rule?.ModeText ?? "未限制";
    }
}
