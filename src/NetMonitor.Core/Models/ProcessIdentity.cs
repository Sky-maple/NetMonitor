namespace NetMonitor.Core.Models;

/// <summary>
/// 一个进程实例的静态信息（不含流量）。由 <c>IProcessResolver</c> 解析并缓存。
/// </summary>
public sealed record ProcessIdentity(
    ProcessKey Key,
    string Name,
    string? ImagePath,
    string? Description,
    DateTimeOffset? StartTime,
    bool IsSystem,
    bool LowConfidence)
{
    /// <summary>UI 上展示的"软件名称"：优先文件描述，其次进程名。</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Description) ? Name : Description;
}
