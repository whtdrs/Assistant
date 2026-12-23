using System.Net;
using System.Net.NetworkInformation;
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

    [Theory]
    [InlineData("2606:4700:4700::1111", true)]
    [InlineData("2001:4860:4860::8888", true)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::1", false)]
    [InlineData("ff02::1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("2001:0:1::1", false)]
    [InlineData("2002:c000:0201::1", false)]
    [InlineData("3ffe::1", false)]
    [InlineData("3fff::1", false)]
    [InlineData("192.0.2.1", false)]
    public void GlobalIpv6AvailabilityRequiresGloballyReachableUnicastAddress(string value, bool expected)
    {
        Assert.Equal(expected, VpnRouteMonitor.IsGlobalUnicastIpv6(IPAddress.Parse(value)));
    }

    [Theory]
    [InlineData(DuplicateAddressDetectionState.Preferred, true)]
    [InlineData(DuplicateAddressDetectionState.Deprecated, true)]
    [InlineData(DuplicateAddressDetectionState.Tentative, false)]
    [InlineData(DuplicateAddressDetectionState.Duplicate, false)]
    [InlineData(DuplicateAddressDetectionState.Invalid, false)]
    public void Ipv6AvailabilityRequiresUsableDuplicateAddressDetectionState(
        DuplicateAddressDetectionState state,
        bool expected)
    {
        Assert.Equal(expected, VpnRouteMonitor.IsUsableGlobalUnicastIpv6(
            IPAddress.Parse("2606:4700:4700::1111"), state));
    }

    [Fact]
    public void TunnelAddressRequirementsMatchAvailableAddressFamilies()
    {
        var ipv4Only = VpnRouteMonitor.GetRequiredTunnelAddresses(requireIpv6: false);
        var dualStack = VpnRouteMonitor.GetRequiredTunnelAddresses(requireIpv6: true);

        Assert.Single(ipv4Only);
        Assert.Equal(IPAddress.Parse("172.19.0.1"), ipv4Only[0]);
        Assert.Equal(2, dualStack.Count);
        Assert.Equal(IPAddress.Parse("172.19.0.1"), dualStack[0]);
        Assert.Equal(IPAddress.Parse("fdfe:dcba:9876::1"), dualStack[1]);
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
