using System.Net;

namespace NetMonitor.Core.Models;

/// <summary>传输层协议。</summary>
public enum TransportProtocol
{
    Tcp,
    Udp,
}

/// <summary>IP 版本。</summary>
public enum IpVersion
{
    V4,
    V6,
}

/// <summary>
/// 连接层（L3）的一条快照记录。来源是 IP Helper 的连接表，<b>不含字节数</b>——
/// Windows 没有按连接的字节计数器，连接级流量只能在第二阶段用 ETW 五元组匹配估算。
/// </summary>
public sealed record ConnectionInfo(
    TransportProtocol Protocol,
    IpVersion IpVersion,
    IPAddress LocalAddress,
    ushort LocalPort,
    IPAddress RemoteAddress,
    ushort RemotePort,
    string State,
    int OwningPid)
{
    public string Endpoint => $"{LocalAddress}:{LocalPort} → {RemoteAddress}:{RemotePort}";
}
