using System.Globalization;

namespace NetMonitor.Core.Formatting;

/// <summary>
/// 字节与速率的人类可读格式。UI 与 Diag 共用同一套格式，避免两处显示口径不一致。
/// </summary>
public static class ByteSizeFormatter
{
    private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB", "PB" };

    /// <summary>格式化为 "12.34 MB"。</summary>
    public static string FormatBytes(long bytes) => FormatCore(bytes, appendPerSecond: false);

    /// <summary>格式化为 "12.34 MB/s"。</summary>
    public static string FormatRate(double bytesPerSecond) => FormatCore(bytesPerSecond, appendPerSecond: true);

    private static string FormatCore(double value, bool appendPerSecond)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0d)
        {
            return appendPerSecond ? "0 B/s" : "0 B";
        }

        int unit = 0;
        while (value >= 1024d && unit < Units.Length - 1)
        {
            value /= 1024d;
            unit++;
        }

        string number = unit == 0
            ? value.ToString("0", CultureInfo.CurrentCulture)
            : value.ToString("0.##", CultureInfo.CurrentCulture);

        return appendPerSecond
            ? $"{number} {Units[unit]}/s"
            : $"{number} {Units[unit]}";
    }
}
