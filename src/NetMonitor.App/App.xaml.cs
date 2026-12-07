using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using NetMonitor.App.Services;
using NetMonitor.App.ViewModels;
using NetMonitor.App.Views;
using NetMonitor.Capture.Etw;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Alerting;
using NetMonitor.Core.Monitoring;
using NetMonitor.Core.Options;
using NetMonitor.Storage;
using Serilog;

namespace NetMonitor.App;

public partial class App : Application
{
    private ServiceProvider? _provider;
    private Mutex? _singleInstanceMutex;
    private EtwNetworkCollector? _collector;
    private ISnapshotSource? _source;
    private SqliteHistoryStore? _history;
    private TrayIconService? _tray;
    private ShellWindow? _window;
    private bool _exiting;
    private MonitorOptions? _options;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppPaths.EnsureCreated();
        ConfigureSerilog();
        HookGlobalExceptionHandlers();

        if (!TryAcquireSingleInstance())
        {
            MessageBox.Show(
                "NetMonitor 已经在运行了。\n\n请在系统托盘或任务栏找到已打开的窗口。",
                "NetMonitor",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            Shutdown();
            return;
        }

        try
        {
            var loggerFactory = new SerilogLoggerFactory();
            _provider = AppHost.Build(new MonitorOptions(), loggerFactory);

            _options = _provider.GetRequiredService<MonitorOptions>();
            _source = _provider.GetRequiredService<ISnapshotSource>();

            if (!_options.UseBackgroundService)
            {
                _collector = _provider.GetRequiredService<EtwNetworkCollector>();
                _history = _provider.GetRequiredService<SqliteHistoryStore>();
                _history.Start();
            }

            // 告警评估与限速决策都挂在快照上：它们只读不可变快照，不碰采集线程。
            var alerts = _provider.GetRequiredService<AlertService>();
            var throttler = _provider.GetRequiredService<ThrottleController>();
            _source.SnapshotReady += (_, snapshot) =>
            {
                alerts.Evaluate(snapshot);
                throttler.Evaluate(snapshot);
            };

            var shell = _provider.GetRequiredService<ShellViewModel>();
            var window = new ShellWindow
            {
                DataContext = shell,
                MinimizeToTray = _options.MinimizeToTray,
            };

            MainWindow = window;
            _window = window;

            // 关窗等于最小化到托盘；真正退出只能走托盘菜单，确保 ETW/防火墙状态被正确清理。
            window.Closing += (_, args) =>
            {
                if (_exiting)
                {
                    return;
                }

                args.Cancel = true;
                window.Hide();
                _tray?.ShowMessage("NetMonitor", "已最小化到系统托盘，监控仍在后台运行。");
            };

            window.Show();
            _tray = new TrayIconService(ShowMainWindow, RequestExit);

            StartEngine();

            Log.Information("NetMonitor 已启动，日志目录 {Directory}", AppPaths.LogsDirectory);
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "启动失败");
            Log.CloseAndFlush();

            MessageBox.Show(
                "启动失败：" + ex.Message + "\n\n日志：" + AppPaths.LogsDirectory,
                "NetMonitor",
                MessageBoxButton.OK,
                MessageBoxImage.Error);

            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            // StopAsync 内部全部使用 ConfigureAwait(false)，这里同步等待不会死锁。
            _source?.StopAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "停止监控循环时出错");
        }

        try
        {
            _collector?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "停止 ETW 采集时出错");
        }

        try
        {
            // 先停监控循环（它自己会 Flush 一次），再停仓储的定时落库与清理。
            _history?.StopAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "停止历史仓储时出错");
        }

        _provider?.Dispose();

        _tray?.Dispose();
        _window = null;

        if (_singleInstanceMutex is not null)
        {
            try
            {
                _singleInstanceMutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // 不是持有者时忽略
            }

            _singleInstanceMutex.Dispose();
        }

        Log.Information("NetMonitor 退出");
        Log.CloseAndFlush();

        base.OnExit(e);
    }

    private void ShowMainWindow()
    {
        if (_window is null)
        {
            return;
        }

        _window.Show();
        _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private void RequestExit()
    {
        _exiting = true;
        Shutdown();
    }

    private void StartEngine()
    {
        if (_options?.UseBackgroundService == true)
        {
            Log.Information("使用 Windows Service 采集模式，连接命名管道");
            _ = _source?.StartAsync();
            return;
        }

        // 先起 ETW，再起监控循环：否则第一轮快照里进程数据必然是空的。
        try
        {
            _collector?.Start();
        }
        catch (Exception ex)
        {
            // 这里不抛：ETW 失败时仍要能把网卡层数据显示出来（降级模式）
            Log.Error(ex, "ETW 采集启动失败，进入仅网卡层降级模式");
        }

        _ = _source?.StartAsync();
    }

    private static void ConfigureSerilog()
    {
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .Enrich.WithProperty("App", "NetMonitor")
            .WriteTo.File(
                Path.Combine(AppPaths.LogsDirectory, "netmonitor-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                fileSizeLimitBytes: 16L * 1024 * 1024,
                rollOnFileSizeLimit: true,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Category} {Message:lj}{NewLine}{Exception}")
            .CreateLogger();
    }

    private void HookGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Fatal(args.Exception, "UI 线程未处理异常");
            args.Handled = true;

            MessageBox.Show(
                "程序遇到未处理的错误，已记录日志。\n\n" + args.Exception.Message + "\n\n日志：" + AppPaths.LogsDirectory,
                "NetMonitor",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Log.Fatal(args.ExceptionObject as Exception, "后台线程未处理异常，进程即将终止");
            Log.CloseAndFlush();
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error(args.Exception, "未观察的任务异常");
            args.SetObserved();
        };
    }

    private bool TryAcquireSingleInstance()
    {
        // ETW 实时会话同名只能有一个，而且两个实例同时写日志/后续同时写 SQLite 都会打架
        _singleInstanceMutex = new Mutex(initiallyOwned: true, "NetMonitor.SingleInstance", out bool createdNew);

        if (!createdNew)
        {
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }

        return createdNew;
    }
}
