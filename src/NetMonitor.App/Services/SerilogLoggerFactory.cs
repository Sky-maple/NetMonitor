using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;

namespace NetMonitor.App.Services;

/// <summary>
/// 把 <see cref="ILoggerFactory"/>（Core 与 Capture 只依赖这套抽象）桥接到 Serilog。
/// <para>
/// 刻意不引 <c>Serilog.Extensions.Logging</c>：只需要一个几十行的适配器，
/// 少一个依赖就少一次版本冲突。
/// </para>
/// </summary>
public sealed class SerilogLoggerFactory : ILoggerFactory
{
    public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName)
        => new SerilogBridgeLogger(categoryName);

    public void AddProvider(ILoggerProvider provider)
    {
        // 不支持第三方 provider，本项目日志出口固定是 Serilog
    }

    public void Dispose()
    {
        // Serilog 的 Log.CloseAndFlush 由 App 统一负责
    }

    private sealed class SerilogBridgeLogger : Microsoft.Extensions.Logging.ILogger
    {
        private readonly Serilog.ILogger _logger;
        private readonly string _category;

        public SerilogBridgeLogger(string category)
        {
            _category = category;

            // 必须写全 Serilog.Log：本类里有个叫 Log 的方法，会遮蔽 Serilog.Log 这个类型名
            _logger = Serilog.Log.ForContext("Category", Shorten(category));
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel)
            => logLevel != Microsoft.Extensions.Logging.LogLevel.None && _logger.IsEnabled(ToSerilog(logLevel));

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            // 用 {Message} 作为占位符接收已格式化的字符串：
            // Serilog 不会解析参数值里的花括号，所以日志内容里有 { } 也安全。
            _logger.Write(ToSerilog(logLevel), exception, "{Message}", formatter(state, exception));
        }

        private static LogEventLevel ToSerilog(Microsoft.Extensions.Logging.LogLevel level) => level switch
        {
            Microsoft.Extensions.Logging.LogLevel.Trace => LogEventLevel.Verbose,
            Microsoft.Extensions.Logging.LogLevel.Debug => LogEventLevel.Debug,
            Microsoft.Extensions.Logging.LogLevel.Information => LogEventLevel.Information,
            Microsoft.Extensions.Logging.LogLevel.Warning => LogEventLevel.Warning,
            Microsoft.Extensions.Logging.LogLevel.Error => LogEventLevel.Error,
            Microsoft.Extensions.Logging.LogLevel.Critical => LogEventLevel.Fatal,
            _ => LogEventLevel.Information,
        };

        /// <summary>只保留类名，日志里不需要完整命名空间。</summary>
        private static string Shorten(string category)
        {
            int index = category.LastIndexOf('.');
            return index >= 0 && index + 1 < category.Length ? category[(index + 1)..] : category;
        }
    }
}
