using System.Windows;

namespace NetMonitor.App.Views;

public partial class ShellWindow : Window
{
    /// <summary>由 App 注入：最小化时是否隐藏到托盘。</summary>
    public bool MinimizeToTray { get; set; } = true;

    public ShellWindow()
    {
        InitializeComponent();
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized && MinimizeToTray)
            {
                Hide();
            }
        };
    }
}
