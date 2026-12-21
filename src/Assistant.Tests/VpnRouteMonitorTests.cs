using System.Net;
using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnRouteMonitorTests
{

    [Fact]
    public void WindowsRouteLookupReturnsIpv4LoopbackInterface()
    {
        var result = VpnRouteMonitor.TryGetBestInterfaceIndex(
            IPAddress.Loopback, out var interfaceIndex);

        Assert.Equal(0u, result);
        Assert.NotEqual(0u, interfaceIndex);
    }

    [Fact]
    public void WindowsRouteLookupReturnsIpv6LoopbackInterface()
    {
        var result = VpnRouteMonitor.TryGetBestInterfaceIndex(
            IPAddress.IPv6Loopback, out var interfaceIndex);

        Assert.Equal(0u, result);
        Assert.NotEqual(0u, interfaceIndex);
    }

    [Fact]
    public void Ipv4SockaddrUsesWindowsAfInetLayout()
    {
        var address = IPAddress.Parse("1.1.1.1");

        var sockaddr = VpnRouteMonitor.CreateSockaddr(address);

        Assert.Equal(16, sockaddr.Length);
        Assert.Equal((ushort)2, BitConverter.ToUInt16(sockaddr, 0));
        Assert.Equal(new byte[] { 1, 1, 1, 1 }, sockaddr[4..8]);
    }

    [Fact]
    public void Ipv6SockaddrUsesWindowsAfInet6Layout()
    {
        var address = IPAddress.Parse("2606:4700:4700::1111");

        var sockaddr = VpnRouteMonitor.CreateSockaddr(address);

        Assert.Equal(28, sockaddr.Length);
        Assert.Equal((ushort)23, BitConverter.ToUInt16(sockaddr, 0));
        Assert.Equal(address.GetAddressBytes(), sockaddr[8..24]);
    }
}
