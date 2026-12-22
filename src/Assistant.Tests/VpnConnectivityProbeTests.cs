using System.Net;
using System.Net.Sockets;
using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnConnectivityProbeTests
{
    [Fact]
    public void Ipv4InterfaceOptionUsesNetworkByteOrder()
    {
        const int interfaceIndex = 0x01020304;

        var value = VpnConnectivityProbe.GetOutgoingInterfaceOptionValue(
            AddressFamily.InterNetwork, interfaceIndex);

        Assert.Equal(IPAddress.HostToNetworkOrder(interfaceIndex), value);
    }

    [Fact]
    public void Ipv6InterfaceOptionUsesHostByteOrder()
    {
        const int interfaceIndex = 0x01020304;

        var value = VpnConnectivityProbe.GetOutgoingInterfaceOptionValue(
            AddressFamily.InterNetworkV6, interfaceIndex);

        Assert.Equal(interfaceIndex, value);
    }

    [Theory]
    [InlineData(AddressFamily.InterNetwork, SocketOptionLevel.IP)]
    [InlineData(AddressFamily.InterNetworkV6, SocketOptionLevel.IPv6)]
    public void InterfaceOptionUsesMatchingSocketLevel(
        AddressFamily addressFamily,
        SocketOptionLevel expectedLevel)
    {
        Assert.Equal(expectedLevel,
            VpnConnectivityProbe.GetOutgoingInterfaceOptionLevel(addressFamily));
    }

    [Theory]
    [InlineData(AddressFamily.Unspecified)]
    [InlineData(AddressFamily.InterNetwork)]
    [InlineData(AddressFamily.InterNetworkV6)]
    public void InvalidInterfaceIndexIsRejected(AddressFamily addressFamily)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VpnConnectivityProbe.GetOutgoingInterfaceOptionValue(addressFamily, 0));
    }

    [Fact]
    public void UnsupportedAddressFamilyIsRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VpnConnectivityProbe.GetOutgoingInterfaceOptionValue(AddressFamily.Unix, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VpnConnectivityProbe.GetOutgoingInterfaceOptionLevel(AddressFamily.Unix));
    }
}
