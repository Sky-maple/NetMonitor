using System.Windows;

namespace NetMonitor.App.Services;

/// <summary>二次确认对话框的抽象，让 ViewModel 不直接依赖 MessageBox。</summary>
public interface IConfirmationService
{
    bool Confirm(string title, string message, bool dangerous);
}

public sealed class ConfirmationService : IConfirmationService
{
    public bool Confirm(string title, string message, bool dangerous)
        => MessageBox.Show(
               message,
               title,
               MessageBoxButton.YesNo,
               dangerous ? MessageBoxImage.Warning : MessageBoxImage.Question,
               MessageBoxResult.No) == MessageBoxResult.Yes;
}
