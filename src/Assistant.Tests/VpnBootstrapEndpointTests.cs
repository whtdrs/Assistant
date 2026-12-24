using Assistant.Vpn.KillSwitch;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnBootstrapEndpointTests
{
    [Theory]
    [InlineData("1.1.1.1", VpnTransportProtocol.Tcp, 443)]
    [InlineData("10.0.0.5", VpnTransportProtocol.Tcp, 443)]
    [InlineData("192.168.1.20", VpnTransportProtocol.Udp, 51820)]
    [InlineData("2606:4700:4700::1111", VpnTransportProtocol.Udp, 51820)]
    [InlineData("fd12:3456:789a::5", VpnTransportProtocol.Udp, 51820)]
    [InlineData("::ffff:1.1.1.1", VpnTransportProtocol.Tcp, 443)]
    [InlineData("1.1.1.1", VpnTransportProtocol.TcpAndUdp, 8388)]
    public void AcceptsLiteralRemoteUnicastEndpoint(
        string address, VpnTransportProtocol protocol, int port)
    {
        Assert.True(VpnBootstrapEndpoint.TryCreate(address, protocol, port, out var endpoint));
        Assert.NotNull(endpoint);
        Assert.Equal(protocol, endpoint!.Protocol);
        Assert.Equal(port, endpoint.Port);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("example.com")]
    [InlineData("")]
    [InlineData("0.0.0.0")]
    [InlineData("127.0.0.1")]
    [InlineData("0.1.2.3")]
    [InlineData("169.254.1.2")]
    [InlineData("224.0.0.1")]
    [InlineData("240.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("ff02::1")]
    [InlineData("fe80::1")]
    [InlineData("fec0::1")]
    [InlineData("::192.0.2.1")]
    [InlineData("not-an-ip")]
    public void RejectsHostnamesAndNonRemoteAddresses(string address)
    {
        Assert.False(VpnBootstrapEndpoint.TryCreate(
            address, VpnTransportProtocol.Tcp, 443, out var endpoint));
        Assert.Null(endpoint);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void RejectsInvalidPorts(int port)
    {
        Assert.False(VpnBootstrapEndpoint.TryCreate(
            "1.1.1.1", VpnTransportProtocol.Tcp, port, out _));
    }

    [Fact]
    public void RejectsUnsupportedTransportProtocol()
    {
        Assert.False(VpnBootstrapEndpoint.TryCreate(
            "1.1.1.1", (VpnTransportProtocol)1, 443, out _));
    }

    [Fact]
    public void NormalizesIpv4MappedIpv6()
    {
        Assert.True(VpnBootstrapEndpoint.TryCreate(
            "::ffff:1.1.1.1", VpnTransportProtocol.Tcp, 443, out var endpoint));

        Assert.Equal(System.Net.Sockets.AddressFamily.InterNetwork,
            endpoint!.Address.AddressFamily);
    }
}
