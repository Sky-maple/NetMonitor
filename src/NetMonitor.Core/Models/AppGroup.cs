namespace NetMonitor.Core.Models;

/// <summary>
/// 一个"软件"（按镜像路径聚合后的程序级视图），而非单个进程实例。
/// </summary>
public sealed record AppGroup(
    string ImagePath,
    string DisplayName,
    string Name,
    AppCategory Category,
    bool IsCritical,
    int InstanceCount,
    double UploadBytesPerSecond,
    double DownloadBytesPerSecond,
    long UploadBytes,
    long DownloadBytes)
{
    public string CategoryText => AppCategoryText.Of(Category);

    public double TotalBytesPerSecond => UploadBytesPerSecond + DownloadBytesPerSecond;
}

/// <summary>分类文案，放在 Models 层避免 Core 反向依赖 Accounting。</summary>
public static class AppCategoryText
{
    public static string Of(AppCategory category) => category switch
    {
        AppCategory.System => "系统组件",
        AppCategory.User => "个人软件",
        _ => "未知",
    };
}

/// <summary>限速预设档位（NetLimiter 风格的下拉档位）。值为字节/秒。</summary>
public sealed record SpeedPreset(string Label, long BytesPerSecond);

public static class SpeedPresets
{
    public static readonly IReadOnlyList<SpeedPreset> All = new[]
    {
        new SpeedPreset("64 KB/s", 64L * 1024),
        new("256 KB/s", 256L * 1024),
        new("512 KB/s", 512L * 1024),
        new("1 MB/s", 1024L * 1024),
        new("2 MB/s", 2L * 1024 * 1024),
        new("5 MB/s", 5L * 1024 * 1024),
        new("10 MB/s", 10L * 1024 * 1024),
        new("20 MB/s", 20L * 1024 * 1024),
    };

    public static long BytesPerSecondOf(string label)
        => All.FirstOrDefault(p => string.Equals(p.Label, label, StringComparison.Ordinal))?.BytesPerSecond
           ?? 1024L * 1024;
}
