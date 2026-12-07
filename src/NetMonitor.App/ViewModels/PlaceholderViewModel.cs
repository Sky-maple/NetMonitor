using CommunityToolkit.Mvvm.ComponentModel;

namespace NetMonitor.App.ViewModels;

/// <summary>
/// 未实现页面的占位。刻意写明"第几阶段"而不是画假数据——
/// 假数据比空白更糟，会让人以为功能已可用。
/// </summary>
public sealed class PlaceholderViewModel : ViewModelBase
{
    public PlaceholderViewModel(string title, string stage, string description, IReadOnlyList<string> plannedItems)
    {
        Title = title;
        Stage = stage;
        Description = description;
        PlannedItems = plannedItems;
    }

    public string Title { get; }

    public string Stage { get; }

    public string Description { get; }

    public IReadOnlyList<string> PlannedItems { get; }
}
