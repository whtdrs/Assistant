using Assistant.Vpn.KillSwitch;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnBootstrapEndpointTests
{
    [Theory]
    [InlineData("203.0.113.8", VpnTransportProtocol.Tcp, 443)]
    [InlineData("2001:db8::8", VpnTransportProtocol.Udp, 51820)]
    [InlineData("::ffff:203.0.113.8", VpnTransportProtocol.Tcp, 443)]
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
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("ff02::1")]
    [InlineData("fe80::1")]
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
            "203.0.113.8", VpnTransportProtocol.Tcp, port, out _));
    }

    [Fact]
    public void RejectsUnsupportedTransportProtocol()
    {
        Assert.False(VpnBootstrapEndpoint.TryCreate(
            "203.0.113.8", (VpnTransportProtocol)1, 443, out _));
    }

    [Fact]
    public void NormalizesIpv4MappedIpv6()
    {
        Assert.True(VpnBootstrapEndpoint.TryCreate(
            "::ffff:203.0.113.8", VpnTransportProtocol.Tcp, 443, out var endpoint));

        Assert.Equal(System.Net.Sockets.AddressFamily.InterNetwork,
            endpoint!.Address.AddressFamily);
    }
}
