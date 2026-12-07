namespace NetMonitor.Core.Models;

/// <summary>一块网卡是否计入"总量"的判断结果。</summary>
/// <param name="IsExcluded">true = 不计入总量。</param>
/// <param name="Reason">排除原因，用于诊断工具与设置页展示。</param>
public readonly record struct AdapterExclusion(bool IsExcluded, string Reason)
{
    /// <summary>计入。</summary>
    public static AdapterExclusion Kept => new(false, string.Empty);

    public static AdapterExclusion Exclude(string reason) => new(true, reason);
}

/// <summary>
/// 网卡计入策略（L1 口径的唯一决策点）。
/// <para>
/// <b>为什么需要这个策略：</b>GetIfTable2 会返回三类不该计入"总流量"的接口，
/// 在实机上不处理会导致总量翻几倍或重复计数：
/// </para>
/// <list type="number">
/// <item><b>过滤层接口</b>（WFP/LWF/Npcap/QoS）：每块物理网卡上面叠 5~6 层，
/// 计数与底层完全相同，本机 14 块真实网卡对应 86 行 —— 由 IsFilterInterface 直接剔除。</item>
/// <item><b>回环</b>（ifType 24）：本机内部流量，不出网卡。</item>
/// <item><b>隧道/虚拟网卡</b>（ifType 131、ifType 53=propVirtual，以及 TAP/TUN/vEthernet/VMware 等）：
/// 与承载它们的物理网卡统计的是<b>同一批字节</b>，两者都算就是双计。
/// 开着 VPN 时尤其明显。</item>
/// </list>
/// <para>
/// <b>已知局限：</b>关键词匹配是启发式规则，做不到 100% 准确。
/// 第二阶段会改成"按默认路由选主网卡"（GetBestRoute / GetIpForwardTable2），
/// 那个方式有明确语义，不依赖网卡名字。
/// </para>
/// </summary>
public static class AdapterPolicy
{
    public const int IfTypeSoftwareLoopback = 24;

    public const int IfTypeTunnel = 131;

    /// <summary>IANA ifType 53 = propVirtual（厂商自定义虚拟接口）。</summary>
    public const int IfTypeProprietaryVirtual = 53;

    /// <summary>虚拟/叠加网卡的关键词，匹配"名称 + 描述"，忽略大小写。</summary>
    private static readonly string[] VirtualKeywords =
    {
        "virtual",
        "vethernet",
        "hyper-v",
        "wsl",
        "vmware",
        "virtualbox",
        "tap-",
        "tun",
        "vpn",
        "wintun",
        "npcap",
        "loopback",
        "miniport",
        "teredo",
        "isatap",
        "6to4",
        "ip-https",
        "bluetooth",
        "蓝牙",
    };

    /// <summary>
    /// 判断是否计入总量。
    /// </summary>
    /// <param name="sample">网卡采样。</param>
    /// <param name="includeVirtualAdapters">设置项：是否把虚拟/隧道网卡也算进去（默认 false）。</param>
    /// <param name="pinnedAdapterName">指定只统计某块网卡；非 null 时优先于其他规则。</param>
    public static AdapterExclusion Evaluate(
        in AdapterCounterSample sample,
        bool includeVirtualAdapters = false,
        string? pinnedAdapterName = null)
    {
        if (!string.IsNullOrEmpty(pinnedAdapterName))
        {
            return string.Equals(pinnedAdapterName, sample.Name, StringComparison.OrdinalIgnoreCase)
                ? AdapterExclusion.Kept
                : AdapterExclusion.Exclude("未被指定统计");
        }

        // 回环永远不计入：它必然与本机进程流量重复
        if (sample.IfType == IfTypeSoftwareLoopback)
        {
            return AdapterExclusion.Exclude("回环接口");
        }

        if (includeVirtualAdapters)
        {
            return AdapterExclusion.Kept;
        }

        if (sample.IfType == IfTypeTunnel)
        {
            return AdapterExclusion.Exclude("隧道接口(ifType 131)");
        }

        if (sample.IfType == IfTypeProprietaryVirtual)
        {
            return AdapterExclusion.Exclude("虚拟接口(ifType 53)");
        }

        string text = sample.Name + " " + sample.Description;

        foreach (string keyword in VirtualKeywords)
        {
            if (text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return AdapterExclusion.Exclude($"虚拟网卡(命中 \"{keyword}\")");
            }
        }

        return AdapterExclusion.Kept;
    }
}
