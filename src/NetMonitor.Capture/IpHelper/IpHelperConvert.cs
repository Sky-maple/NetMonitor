using System.Buffers.Binary;
using System.Net;

namespace NetMonitor.Capture.IpHelper;

/// <summary>
/// IP Helper 返回值的字节序与格式转换。
/// <para>
/// 单独抽出来是因为这里是<b>最容易静默出错</b>的地方：
/// 端口高低字节反了，80 会变成 20480，程序不报错、只是连接列表全错。
/// 必须能被单元测试直接覆盖，所以做成 public 静态方法。
/// </para>
/// </summary>
public static class IpHelperConvert
{
    /// <summary>
    /// <c>dwLocalPort</c> / <c>dwRemotePort</c> 是"网络字节序的 16 位端口塞在 32 位整数里"。
    /// 直接强转会得到 80 → 20480 这种结果，必须手动交换高低字节。
    /// </summary>
    public static ushort NetworkToHostPort(uint port)
        => (ushort)(((port & 0xFFu) << 8) | ((port >> 8) & 0xFFu));

    /// <summary>
    /// <c>dwLocalAddr</c> / <c>dwRemoteAddr</c> 同样是网络字节序。
    /// PtrToStructure 按小端读出为 uint 后数值是"字节颠倒"的，
    /// 因此再按小端写回字节数组，即可还原成正确的网络序地址字节。
    /// </summary>
    public static IPAddress ToIpV4(uint address)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, address);
        return new IPAddress(bytes);
    }

    /// <summary>MIB_TCP_STATE → 可读名。</summary>
    public static string TcpStateName(uint state) => state switch
    {
        1 => "Closed",
        2 => "Listen",
        3 => "SynSent",
        4 => "SynReceived",
        5 => "Established",
        6 => "FinWait1",
        7 => "FinWait2",
        8 => "CloseWait",
        9 => "Closing",
        10 => "LastAck",
        11 => "TimeWait",
        12 => "DeleteTcb",
        _ => $"Unknown({state})",
    };
}
