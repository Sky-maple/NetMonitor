namespace NetMonitor.Core.Models;

/// <summary>
/// 网卡层（L1）原始计数器采样。所有字节数都是 NDIS 层的"上线字节"，
/// 含链路头/TCP-IP 头/TCP 重传，和进程层（ETW）的口径不同，禁止相加或相减求差额。
/// </summary>
/// <param name="Luid">网卡本地唯一标识（NET_LUID 的 64 位值），用于跨采样稳定匹配。</param>
/// <param name="Index">接口索引，和 <c>netstat</c>/WMI 的 InterfaceIndex 对应。</param>
/// <param name="Name">连接名称，例如"以太网""WLAN"。</param>
/// <param name="Description">适配器描述，例如"Intel(R) Ethernet Connection ..."。</param>
/// <param name="IfType">IANA ifType。24=回环，131=隧道，这两个默认不计入总量。</param>
/// <param name="IsUp">OperStatus == Up。</param>
/// <param name="LinkSpeed">链路速率（bit/s），可能为 0。</param>
/// <param name="IsFilterInterface">
/// 是否为"过滤层接口"（NDIS lightweight filter / WFP 过滤驱动虚拟出来的接口）。
/// <para>
/// <b>这是实机踩出来的坑：</b><c>GetIfTable2</c> 会把每块物理网卡上面的每一层过滤驱动
/// 都各返回一行（WFP Native MAC、Huorong NDIS Filter、Npcap、QoS Scheduler…），
/// 本机 14 块真实网卡对应 86 行。这些行的字节计数与底层网卡<b>完全相同</b>，
/// 若一并计入总量，流量会翻 5~6 倍。必须按 MIB_IF_ROW2 的 FilterInterface 位排除。
/// </para>
/// </param>
/// <param name="InOctets">累计接收字节（= 下载方向），单调递增。</param>
/// <param name="OutOctets">累计发送字节（= 上传方向），单调递增。</param>
public readonly record struct AdapterCounterSample(
    ulong Luid,
    uint Index,
    string Name,
    string Description,
    int IfType,
    bool IsUp,
    ulong LinkSpeed,
    bool IsFilterInterface,
    ulong InOctets,
    ulong OutOctets);
