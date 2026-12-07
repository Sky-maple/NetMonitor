using System.Drawing;
using System.Windows.Forms;

namespace NetMonitor.App.Services;

/// <summary>
/// 系统托盘。窗口最小化后隐藏到托盘，双击托盘图标恢复；退出只能从托盘菜单走，
/// 避免误关窗口时把 ETW 会话和防火墙状态留下。
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly Action _showWindow;
    private readonly Action _exit;

    public TrayIconService(Action showWindow, Action exit)
    {
        _showWindow = showWindow;
        _exit = exit;

        var menu = new ContextMenuStrip();
        menu.Items.Add("显示主窗口", null, (_, _) => _showWindow());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出 NetMonitor", null, (_, _) => _exit());

        _icon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "NetMonitor · 全进程网络流量监控",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => _showWindow();
    }

    public void ShowMessage(string title, string text)
        => _icon.ShowBalloonTip(3000, title, text, ToolTipIcon.Info);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
