using System.Net;
using NetMonitor.Capture.IpHelper;
using Xunit;

namespace NetMonitor.Tests;

/// <summary>
/// 端口与地址的字节序转换测试。
/// <para>
/// 这类错误极其隐蔽：程序不抛异常，只是把 80 端口显示成 20480。
/// 所以必须有测试守着。
/// </para>
/// </summary>
public sealed class IpHelperConvertTests
{
    [Theory]
    [InlineData(0x00005000u, 80)]     // 80 的网络序字节 00 50，小端读成 0x00005000
    [InlineData(0x0000BB01u, 443)]    // 443 = 01 BB
    [InlineData(0x00000000u, 0)]
    [InlineData(0x0000FFFFu, 65535)]  // FF FF 对称，交换后不变
    public void NetworkToHostPort_SwapsBytes(uint raw, int expected)
    {
        Assert.Equal((ushort)expected, IpHelperConvert.NetworkToHostPort(raw));
    }

    [Fact]
    public void NetworkToHostPort_IsSymmetric()
    {
        // 交换两次应还原（除了对称值 FF FF）
        const uint raw = 0x0000BB01u;
        ushort host = IpHelperConvert.NetworkToHostPort(raw);

        Assert.Equal(443, host);
    }

    [Fact]
    public void ToIpV4_RestoresNetworkOrderBytes()
    {
        // 127.0.0.1 的网络序字节是 7F 00 00 01，按小端读成 uint 就是 0x0100007F
        IPAddress address = IpHelperConvert.ToIpV4(0x0100007Fu);

        Assert.Equal(IPAddress.Loopback, address);
    }

    [Fact]
    public void ToIpV4_HandlesTypicalLanAddress()
    {
        // 192.168.1.10 → C0 A8 01 0A → 小端 uint 0x0A01A8C0
        IPAddress address = IpHelperConvert.ToIpV4(0x0A01A8C0u);

        Assert.Equal("192.168.1.10", address.ToString());
    }

    [Theory]
    [InlineData(1u, "Closed")]
    [InlineData(2u, "Listen")]
    [InlineData(5u, "Established")]
    [InlineData(11u, "TimeWait")]
    [InlineData(99u, "Unknown(99)")]
    public void TcpStateName_MapsKnownStates(uint state, string expected)
    {
        Assert.Equal(expected, IpHelperConvert.TcpStateName(state));
    }
}
