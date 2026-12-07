using NetMonitor.Core.Models;

namespace NetMonitor.Capture.Etw;

/// <summary>流量方向。ETW 事件只告诉我们"发送"还是"接收"，不直接给"上传/下载"。</summary>
public enum TrafficDirection
{
    None = 0,

    /// <summary>发送 = 上传。</summary>
    Upload = 1,

    /// <summary>接收 = 下载。</summary>
    Download = 2,
}

/// <summary>
/// ETW 事件到"方向 + 字节数"的映射表。
/// <para>
/// <b>为什么不硬编码事件 ID：</b>Microsoft-Windows-Kernel-Network 的事件 ID 在不同
/// Windows 版本上有细微差异，而 manifest 里的事件名（含 Send/Recv）语义更稳定。
/// 所以优先用事件名判断方向，ID 表只作为兜底。
/// </para>
/// <para>
/// 映射是否正确不需要"猜"——<c>NetMonitor.Diag etw --dump</c> 会把真实事件的
/// EventID / EventName / PayloadNames 打出来，对照本表即可确认。
/// </para>
/// </summary>
public static class EtwEventMapping
{
    /// <summary>PID 字段的候选名（不同版本大小写/命名有差异）。</summary>
    public static readonly string[] PidFieldNames = { "PID", "ProcessId", "Pid", "ProcessID", "PId" };

    /// <summary>字节数字段的候选名。</summary>
    public static readonly string[] SizeFieldNames = { "size", "Size", "NumBytes", "Bytes", "Count", "Length", "ByteCount" };

    /// <summary>源/目标地址字段候选名（大小写与命名因 Windows 版本而异）。</summary>
    public static readonly string[] SourceAddressNames = { "sAddr", "saddr", "SourceAddress", "SrcAddr", "LocalAddress" };

    public static readonly string[] DestinationAddressNames = { "dAddr", "daddr", "DestinationAddress", "DstAddr", "RemoteAddress" };

    public static readonly string[] SourcePortNames = { "sPort", "sport", "SourcePort", "SrcPort" };

    public static readonly string[] DestinationPortNames = { "dPort", "dport", "DestinationPort", "DstPort" };

    /// <summary>
    /// 文档中给出的 Kernel-Network 事件 ID 表：
    /// 10/11 = IPv4 TCP 发送/接收，12/13 = IPv6 TCP，14/15 = IPv4 UDP，16/17 = IPv6 UDP。
    /// </summary>
    private static readonly Dictionary<int, TrafficDirection> IdToDirection = new()
    {
        [10] = TrafficDirection.Upload,
        [11] = TrafficDirection.Download,
        [12] = TrafficDirection.Upload,
        [13] = TrafficDirection.Download,
        [14] = TrafficDirection.Upload,
        [15] = TrafficDirection.Download,
        [16] = TrafficDirection.Upload,
        [17] = TrafficDirection.Download,
    };

    /// <summary>按事件名优先、事件 ID 兜底地判定方向。</summary>
    public static TrafficDirection ResolveDirection(int eventId, string? eventName)
    {
        if (!string.IsNullOrEmpty(eventName))
        {
            if (eventName.Contains("recv", StringComparison.OrdinalIgnoreCase)
                || eventName.Contains("receiv", StringComparison.OrdinalIgnoreCase))
            {
                return TrafficDirection.Download;
            }

            if (eventName.Contains("send", StringComparison.OrdinalIgnoreCase)
                || eventName.Contains("sent", StringComparison.OrdinalIgnoreCase))
            {
                return TrafficDirection.Upload;
            }
        }

        return IdToDirection.TryGetValue(eventId, out TrafficDirection direction)
            ? direction
            : TrafficDirection.None;
    }

    /// <summary>能否按 ID 表确定方向（供诊断工具提示"这条是靠 ID 猜的"）。</summary>
    public static bool IsKnownId(int eventId) => IdToDirection.ContainsKey(eventId);

    /// <summary>
    /// 判定事件属于 TCP 还是 UDP、IPv4 还是 IPv6。优先事件名，其次事件 ID 表。
    /// 判不出来时返回 false——连接级估算宁可缺，也不要把 UDP 流算到 TCP 头上。
    /// </summary>
    public static bool TryResolveFlowKind(
        int eventId,
        string? eventName,
        out TransportProtocol protocol,
        out IpVersion version)
    {
        string name = eventName ?? string.Empty;
        bool isUdp = name.Contains("udp", StringComparison.OrdinalIgnoreCase)
                     || eventId is 14 or 15 or 16 or 17;
        bool isTcp = name.Contains("tcp", StringComparison.OrdinalIgnoreCase)
                     || eventId is 10 or 11 or 12 or 13;

        protocol = isUdp ? TransportProtocol.Udp : isTcp ? TransportProtocol.Tcp : default;
        if (!isUdp && !isTcp)
        {
            version = default;
            return false;
        }

        bool isV6 = name.Contains("ipv6", StringComparison.OrdinalIgnoreCase)
                    || eventId is 12 or 13 or 16 or 17
                    || name.Contains("v6", StringComparison.OrdinalIgnoreCase);
        version = isV6 ? IpVersion.V6 : IpVersion.V4;
        return true;
    }
}
