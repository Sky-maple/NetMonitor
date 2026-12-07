using System.Net;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using NetMonitor.Capture.Native;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Models;

namespace NetMonitor.Capture.IpHelper;

/// <summary>
/// 连接层（L3）读取器：一次枚举 TCP4 / TCP6 / UDP4 / UDP6 四张表。
/// <para>
/// 得到的只是"某一瞬间有哪些连接、属于哪个 PID"，<b>没有任何字节数</b>。
/// 这与进程层（ETW）是两个完全不同的口径，不要指望能对上。
/// </para>
/// </summary>
public sealed class IpHelperConnectionReader : IConnectionReader
{
    private readonly ILogger<IpHelperConnectionReader> _logger;

    public IpHelperConnectionReader(ILogger<IpHelperConnectionReader> logger)
    {
        _logger = logger;
    }

    public IReadOnlyList<ConnectionInfo> Read()
    {
        var result = new List<ConnectionInfo>(256);

        AppendOrLog(result, ReadTcp4, "TCP/IPv4");
        AppendOrLog(result, ReadTcp6, "TCP/IPv6");
        AppendOrLog(result, ReadUdp4, "UDP/IPv4");
        AppendOrLog(result, ReadUdp6, "UDP/IPv6");

        return result;
    }

    private void AppendOrLog(List<ConnectionInfo> target, Func<List<ConnectionInfo>> read, string name)
    {
        try
        {
            target.AddRange(read());
        }
        catch (Exception ex)
        {
            // 单张表失败不影响其他表，但要留痕——否则用户会看到"连接数莫名变少"。
            _logger.LogWarning(ex, "{Name} 连接表读取失败", name);
        }
    }

    private static List<ConnectionInfo> ReadTcp4()
    {
        int rowSize = Marshal.SizeOf<NativeMethods.MIB_TCPROW_OWNER_PID>();
        IntPtr buffer = AcquireTcpBuffer(NativeMethods.AfInet, NativeMethods.TcpTableClass.OwnerPidAll, out int count);
        if (buffer == IntPtr.Zero)
        {
            return new List<ConnectionInfo>();
        }

        try
        {
            var list = new List<ConnectionInfo>(count);
            IntPtr row = IntPtr.Add(buffer, 4);

            for (int i = 0; i < count; i++)
            {
                var raw = Marshal.PtrToStructure<NativeMethods.MIB_TCPROW_OWNER_PID>(row);
                row = IntPtr.Add(row, rowSize);

                list.Add(new ConnectionInfo(
                    TransportProtocol.Tcp,
                    IpVersion.V4,
                    IpHelperConvert.ToIpV4(raw.LocalAddr),
                    IpHelperConvert.NetworkToHostPort(raw.LocalPort),
                    IpHelperConvert.ToIpV4(raw.RemoteAddr),
                    IpHelperConvert.NetworkToHostPort(raw.RemotePort),
                    IpHelperConvert.TcpStateName(raw.State),
                    (int)raw.OwningPid));
            }

            return list;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static List<ConnectionInfo> ReadTcp6()
    {
        int rowSize = Marshal.SizeOf<NativeMethods.MIB_TCP6ROW_OWNER_PID>();
        IntPtr buffer = AcquireTcpBuffer(NativeMethods.AfInet6, NativeMethods.TcpTableClass.OwnerPidAll, out int count);
        if (buffer == IntPtr.Zero)
        {
            return new List<ConnectionInfo>();
        }

        try
        {
            var list = new List<ConnectionInfo>(count);
            IntPtr row = IntPtr.Add(buffer, 4);

            for (int i = 0; i < count; i++)
            {
                var raw = Marshal.PtrToStructure<NativeMethods.MIB_TCP6ROW_OWNER_PID>(row);
                row = IntPtr.Add(row, rowSize);

                list.Add(new ConnectionInfo(
                    TransportProtocol.Tcp,
                    IpVersion.V6,
                    new IPAddress(raw.LocalAddr ?? new byte[16]),
                    IpHelperConvert.NetworkToHostPort(raw.LocalPort),
                    new IPAddress(raw.RemoteAddr ?? new byte[16]),
                    IpHelperConvert.NetworkToHostPort(raw.RemotePort),
                    IpHelperConvert.TcpStateName(raw.State),
                    (int)raw.OwningPid));
            }

            return list;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static List<ConnectionInfo> ReadUdp4()
    {
        int rowSize = Marshal.SizeOf<NativeMethods.MIB_UDPROW_OWNER_PID>();
        IntPtr buffer = AcquireUdpBuffer(NativeMethods.AfInet, out int count);
        if (buffer == IntPtr.Zero)
        {
            return new List<ConnectionInfo>();
        }

        try
        {
            var list = new List<ConnectionInfo>(count);
            IntPtr row = IntPtr.Add(buffer, 4);

            for (int i = 0; i < count; i++)
            {
                var raw = Marshal.PtrToStructure<NativeMethods.MIB_UDPROW_OWNER_PID>(row);
                row = IntPtr.Add(row, rowSize);

                // UDP 无连接：对端一律视为未指定，用 0.0.0.0:0 表达。
                list.Add(new ConnectionInfo(
                    TransportProtocol.Udp,
                    IpVersion.V4,
                    IpHelperConvert.ToIpV4(raw.LocalAddr),
                    IpHelperConvert.NetworkToHostPort(raw.LocalPort),
                    IPAddress.Any,
                    0,
                    "UDP",
                    (int)raw.OwningPid));
            }

            return list;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static List<ConnectionInfo> ReadUdp6()
    {
        int rowSize = Marshal.SizeOf<NativeMethods.MIB_UDP6ROW_OWNER_PID>();
        IntPtr buffer = AcquireUdp6Buffer(out int count);
        if (buffer == IntPtr.Zero)
        {
            return new List<ConnectionInfo>();
        }

        try
        {
            var list = new List<ConnectionInfo>(count);
            IntPtr row = IntPtr.Add(buffer, 4);

            for (int i = 0; i < count; i++)
            {
                var raw = Marshal.PtrToStructure<NativeMethods.MIB_UDP6ROW_OWNER_PID>(row);
                row = IntPtr.Add(row, rowSize);

                list.Add(new ConnectionInfo(
                    TransportProtocol.Udp,
                    IpVersion.V6,
                    new IPAddress(raw.LocalAddr ?? new byte[16]),
                    IpHelperConvert.NetworkToHostPort(raw.LocalPort),
                    IPAddress.IPv6Any,
                    0,
                    "UDP",
                    (int)raw.OwningPid));
            }

            return list;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // ---------- 两段式分配：先问长度，再取数据 ----------

    private static IntPtr AcquireTcpBuffer(int af, NativeMethods.TcpTableClass tableClass, out int count)
    {
        int size = 0;
        uint status = NativeMethods.GetExtendedTcpTable(IntPtr.Zero, ref size, false, af, tableClass, 0);

        if (status != NativeMethods.ErrorInsufficientBuffer && status != NativeMethods.ErrorSuccess)
        {
            throw new InvalidOperationException($"GetExtendedTcpTable(af={af}) 预检失败，错误码 {status}");
        }

        if (size <= 0)
        {
            count = 0;
            return IntPtr.Zero;
        }

        IntPtr buffer = Marshal.AllocHGlobal(size);
        status = NativeMethods.GetExtendedTcpTable(buffer, ref size, false, af, tableClass, 0);

        if (status != NativeMethods.ErrorSuccess)
        {
            Marshal.FreeHGlobal(buffer);
            throw new InvalidOperationException($"GetExtendedTcpTable(af={af}) 取表失败，错误码 {status}");
        }

        count = Marshal.ReadInt32(buffer);
        return buffer;
    }

    private static IntPtr AcquireUdpBuffer(int af, out int count)
    {
        int size = 0;
        uint status = NativeMethods.GetExtendedUdpTable(IntPtr.Zero, ref size, false, af, NativeMethods.UdpTableClass.OwnerPid, 0);

        if (status != NativeMethods.ErrorInsufficientBuffer && status != NativeMethods.ErrorSuccess)
        {
            throw new InvalidOperationException($"GetExtendedUdpTable(af={af}) 预检失败，错误码 {status}");
        }

        if (size <= 0)
        {
            count = 0;
            return IntPtr.Zero;
        }

        IntPtr buffer = Marshal.AllocHGlobal(size);
        status = NativeMethods.GetExtendedUdpTable(buffer, ref size, false, af, NativeMethods.UdpTableClass.OwnerPid, 0);

        if (status != NativeMethods.ErrorSuccess)
        {
            Marshal.FreeHGlobal(buffer);
            throw new InvalidOperationException($"GetExtendedUdpTable(af={af}) 取表失败，错误码 {status}");
        }

        count = Marshal.ReadInt32(buffer);
        return buffer;
    }

    private static IntPtr AcquireUdp6Buffer(out int count)
        => AcquireUdpBuffer(NativeMethods.AfInet6, out count);
}
