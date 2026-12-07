using System.Net;

namespace NetMonitor.Core.Models;

/// <summary>
/// 连接层（L3）的一条展示记录：五元组来自 IP Helper，字节数来自 ETW 五元组匹配的<b>估算</b>。
/// <para>
/// <b>为什么必须标注"估算"：</b>Windows 没有按 socket 的字节计数器。IP Helper 的连接表只有
/// 五元组、状态和 PID；要把字节挂到某条连接上，只能拿 ETW 事件里的地址/端口去匹配。
/// UDP 是无连接的，端点的生命周期与 TCP 不同；ETW 事件也可能在连接表采样之后才到达。
/// 因此这里的字节数只能作为"这条连接大概传了多少"的参考，绝不能与 L1/L2 相加校验。
/// </para>
/// </summary>
public sealed record ConnectionSnapshot(
    TransportProtocol Protocol,
    IpVersion IpVersion,
    IPAddress LocalAddress,
    ushort LocalPort,
    IPAddress RemoteAddress,
    ushort RemotePort,
    string State,
    int OwningPid,
    string? ProcessName,
    string? ProcessDisplayName,
    string? ImagePath,
    long UploadBytesEstimated,
    long DownloadBytesEstimated,
    DateTimeOffset? FirstSeenUtc,
    DateTimeOffset? LastSeenUtc,
    bool HasByteEstimate)
{
    /// <summary>标准化的五元组展示文本。</summary>
    public string Endpoint => $"{LocalAddress}:{LocalPort} → {RemoteAddress}:{RemotePort}";

    public string ProtocolText => $"{Protocol}/{IpVersion}";

    /// <summary>连接已存活时长；无 ETW 观测时间时返回 null。</summary>
    public TimeSpan? AgeUtc(DateTimeOffset now)
        => FirstSeenUtc is { } first ? now - first : null;

    public double TotalBytesEstimated => (double)UploadBytesEstimated + DownloadBytesEstimated;
}
