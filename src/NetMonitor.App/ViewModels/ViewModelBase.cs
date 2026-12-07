using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace NetMonitor.App.ViewModels;

/// <summary>
/// 所有 ViewModel 的基类。除了 <see cref="ObservableObject"/> 的属性通知，
/// 只补一件事：把"后台线程产生的数据"安全地搬到 UI 线程。
/// </summary>
public abstract class ViewModelBase : ObservableObject
{
    /// <summary>
    /// 在 UI 线程上执行。采集线程每秒钟调用一次，因此用 BeginInvoke（不阻塞采集）。
    /// </summary>
    protected static void OnUiThread(Action action)
    {
        Application? application = Application.Current;

        if (application is null)
        {
            // 单元测试/设计器环境没有 Application
            action();
            return;
        }

        Dispatcher dispatcher = application.Dispatcher;

        if (dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.BeginInvoke(action, DispatcherPriority.Background);
        }
    }
}
