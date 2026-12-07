using System.Runtime.InteropServices;
using System.Text;

namespace NetMonitor.Capture.Native;

/// <summary>
/// 原生 API 声明与结构体。集中在一个文件，方便逐个核对与 MSDN 的字段顺序。
/// <para>
/// 这里最大的风险不是"调用失败"，而是"结构体布局错位导致读到垃圾值但依然返回成功"。
/// 所以每个用到结构体的读取器都配了自检（见 <c>AdapterCounterReader</c> 的合理性校验
/// 与 <c>NetMonitor.Diag ifcheck</c> 的交叉比对）。
/// </para>
/// </summary>
internal static class NativeMethods
{
    internal const int ErrorSuccess = 0;
    internal const int ErrorInsufficientBuffer = 122;

    internal const int AfInet = 2;
    internal const int AfInet6 = 23;

    /// <summary>只查询信息，不读内存，权限要求最低，够用即可。</summary>
    internal const uint ProcessQueryLimitedInformation = 0x1000;

    // ---------- IP Helper ----------

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    internal static extern uint GetIfTable2(out IntPtr table);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    internal static extern void FreeMibTable(IntPtr table);

    [DllImport("iphlpapi.dll")]
    internal static extern uint GetExtendedTcpTable(
        IntPtr tcpTable,
        ref int size,
        [MarshalAs(UnmanagedType.Bool)] bool order,
        int af,
        TcpTableClass tableClass,
        uint reserved);

    [DllImport("iphlpapi.dll")]
    internal static extern uint GetExtendedUdpTable(
        IntPtr udpTable,
        ref int size,
        [MarshalAs(UnmanagedType.Bool)] bool order,
        int af,
        UdpTableClass tableClass,
        uint reserved);

    // ---------- 进程 ----------

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    internal static extern IntPtr OpenProcess(
        uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        int processId);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool QueryFullProcessImageNameW(
        IntPtr process,
        uint flags,
        [Out] StringBuilder exeName,
        ref uint size);

    // FILETIME 是两个 DWORD（共 8 字节，无填充），直接用 long 接收是安全的。
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetProcessTimes(
        IntPtr process,
        out long creationTime,
        out long exitTime,
        out long kernelTime,
        out long userTime);

    // ---------- 连接表枚举 ----------

    /// <summary>TCP_TABLE_CLASS，取值从 0 开始，OWNER_PID_ALL = 5。</summary>
    internal enum TcpTableClass
    {
        BasicListener = 0,
        BasicConnections = 1,
        BasicAll = 2,
        OwnerPidListener = 3,
        OwnerPidConnections = 4,
        OwnerPidAll = 5,
        OwnerModuleListener = 6,
        OwnerModuleConnections = 7,
        OwnerModuleAll = 8,
    }

    /// <summary>UDP_TABLE_CLASS，OWNER_PID = 1。</summary>
    internal enum UdpTableClass
    {
        Basic = 0,
        OwnerPid = 1,
        OwnerModule = 2,
    }

    // ---------- 网卡结构 ----------

    /// <summary>MIB_IF_ROW2。字段顺序必须与 MSDN 完全一致。</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct MIB_IF_ROW2
    {
        internal ulong InterfaceLuid;
        internal uint InterfaceIndex;
        internal Guid InterfaceGuid;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)]
        internal string? Alias;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)]
        internal string? Description;

        internal uint PhysicalAddressLength;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        internal byte[]? PhysicalAddress;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        internal byte[]? PermanentPhysicalAddress;

        internal uint Mtu;
        internal uint Type;
        internal uint TunnelType;
        internal uint MediaType;
        internal uint PhysicalMediumType;
        internal uint AccessType;
        internal uint DirectionType;

        /// <summary>位域（8 个 BOOLEAN:1），整体占 1 字节，后续字段按 4 字节对齐。</summary>
        internal byte InterfaceAndOperStatusFlags;

        internal uint OperStatus;
        internal uint AdminStatus;
        internal uint MediaConnectState;
        internal Guid NetworkGuid;
        internal uint ConnectionType;

        internal ulong TransmitLinkSpeed;
        internal ulong ReceiveLinkSpeed;

        // 注意：以下 18 个计数器的顺序是【实机验证过的】，不是凭文档猜的。
        // 验证方法：InUcastOctets + InMulticastOctets + InBroadcastOctets 必须精确等于 InOctets，
        // 且 OutOctets 必须等于 .NET NetworkInterface.GetIPStatistics().BytesSent。
        // 详见 docs/01-技术方案设计.md §2.1 的"实测结论"。
        internal ulong InOctets;
        internal ulong InUcastPkts;
        internal ulong InNUcastPkts;
        internal ulong InDiscards;
        internal ulong InErrors;
        internal ulong InUnknownProtos;
        internal ulong InUcastOctets;
        internal ulong InMulticastOctets;
        internal ulong InBroadcastOctets;

        internal ulong OutOctets;
        internal ulong OutUcastPkts;
        internal ulong OutNUcastPkts;
        internal ulong OutDiscards;
        internal ulong OutErrors;
        internal ulong OutUcastOctets;
        internal ulong OutMulticastOctets;
        internal ulong OutBroadcastOctets;
        internal ulong OutQLen;
    }

    // ---------- 连接表结构 ----------

    [StructLayout(LayoutKind.Sequential)]
    internal struct MIB_TCPROW_OWNER_PID
    {
        internal uint State;
        internal uint LocalAddr;
        internal uint LocalPort;
        internal uint RemoteAddr;
        internal uint RemotePort;
        internal uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MIB_TCP6ROW_OWNER_PID
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        internal byte[]? LocalAddr;

        internal uint LocalScopeId;
        internal uint LocalPort;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        internal byte[]? RemoteAddr;

        internal uint RemoteScopeId;
        internal uint RemotePort;
        internal uint State;
        internal uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MIB_UDPROW_OWNER_PID
    {
        internal uint LocalAddr;
        internal uint LocalPort;
        internal uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MIB_UDP6ROW_OWNER_PID
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        internal byte[]? LocalAddr;

        internal uint LocalScopeId;
        internal uint LocalPort;
        internal uint OwningPid;
    }
}
