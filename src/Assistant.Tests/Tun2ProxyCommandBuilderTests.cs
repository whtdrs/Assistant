using System.Net;
using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class Tun2ProxyCommandBuilderTests
{
    [Fact]
    public void BuildsLoopbackSocksCommandAndBypassesAllResolvedServerAddresses()
    {
        var arguments = Tun2ProxyCommandBuilder.BuildArguments(
            32145,
            new[] { IPAddress.Parse("203.0.113.12"), IPAddress.Parse("2001:db8::12") },
            IPAddress.Parse("1.1.1.1"));

        Assert.Contains("--tun", arguments);
        Assert.Equal("AssistantVPN", arguments[arguments.ToList().IndexOf("--tun") + 1]);
        Assert.Equal("socks5://127.0.0.1:32145", arguments[arguments.ToList().IndexOf("--proxy") + 1]);
        Assert.Contains("--ipv6-enabled", arguments);
        Assert.Equal(2, arguments.Count(value => value == "--bypass"));
        Assert.Contains("203.0.113.12", arguments);
        Assert.Contains("2001:db8::12", arguments);
        Assert.Equal("1.1.1.1", arguments[arguments.ToList().IndexOf("--dns-addr") + 1]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public void RejectsInvalidSocksPorts(int port)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Tun2ProxyCommandBuilder.BuildArguments(
                port, new[] { IPAddress.Parse("203.0.113.12") }, IPAddress.Parse("1.1.1.1")));
    }

    [Fact]
    public void RejectsMissingOrUnsafeBypassAddresses()
    {
        Assert.Throws<ArgumentException>(() =>
            Tun2ProxyCommandBuilder.BuildArguments(
                1080, Array.Empty<IPAddress>(), IPAddress.Parse("1.1.1.1")));

        Assert.Throws<ArgumentException>(() =>
            Tun2ProxyCommandBuilder.BuildArguments(
                1080, new[] { IPAddress.Loopback }, IPAddress.Parse("1.1.1.1")));
    }

    [Fact]
    public void RejectsLoopbackAndUnspecifiedDnsResolvers()
    {
        Assert.Throws<ArgumentException>(() =>
            Tun2ProxyCommandBuilder.BuildArguments(
                1080, new[] { IPAddress.Parse("203.0.113.12") }, IPAddress.Loopback));

        Assert.Throws<ArgumentException>(() =>
            Tun2ProxyCommandBuilder.BuildArguments(
                1080, new[] { IPAddress.Parse("203.0.113.12") }, IPAddress.Any));
    }

    [Theory]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("169.254.1.1")]
    [InlineData("ff02::1")]
    [InlineData("fe80::1")]
    [InlineData("::ffff:1.1.1.1")]
    public void RejectsNonUnicastDnsResolvers(string address)
    {
        Assert.Throws<ArgumentException>(() =>
            Tun2ProxyCommandBuilder.BuildArguments(
                1080,
                new[] { IPAddress.Parse("203.0.113.12") },
                IPAddress.Parse(address)));
    }

    [Fact]
    public void OmitsIpv6SwitchWhenDisabled()
    {
        var arguments = Tun2ProxyCommandBuilder.BuildArguments(
            1080,
            new[] { IPAddress.Parse("203.0.113.12") },
            IPAddress.Parse("9.9.9.9"),
            enableIpv6: false);

        Assert.DoesNotContain("--ipv6-enabled", arguments);
    }
    [Fact]
    public void AllowsPrivateLanVpnEndpointForRouteBypass()
    {
        var arguments = Tun2ProxyCommandBuilder.BuildArguments(
            1080,
            new[] { IPAddress.Parse("192.168.1.25") },
            IPAddress.Parse("1.1.1.1"));

        Assert.Contains("192.168.1.25", arguments);
    }

    [Theory]
    [InlineData("0.1.2.3")]
    [InlineData("169.254.1.1")]
    [InlineData("224.0.0.1")]
    [InlineData("240.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("ff02::1")]
    [InlineData("fec0::1")]
    [InlineData("::ffff:192.0.2.1")]
    public void RejectsMulticastBypassAddresses(string address)
    {
        Assert.Throws<ArgumentException>(() =>
            Tun2ProxyCommandBuilder.BuildArguments(
                1080, new[] { IPAddress.Parse(address) }, IPAddress.Parse("1.1.1.1")));
    }

}
