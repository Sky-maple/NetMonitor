using System.Windows.Controls;

namespace NetMonitor.App.Views;

/// <summary>连接详情页。所有状态在 ViewModel 里，这里只承载 XAML。</summary>
public sealed partial class ConnectionsView : UserControl
{
    public ConnectionsView()
    {
        InitializeComponent();
    }
}
