using System.Net;
using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnDnsResolverTests
{
    [Fact]
    public void SystemProfileKeepsPublicResolversAndRejectsLocalResolvers()
    {
        IPAddress[] input =
        [
            IPAddress.Parse("192.168.1.1"),
            IPAddress.Parse("10.0.0.1"),
            IPAddress.Loopback,
            IPAddress.Parse("169.254.1.1"),
            IPAddress.Parse("172.16.0.1"),
            IPAddress.Parse("100.64.0.1"),
            IPAddress.Parse("224.0.0.1"),
            IPAddress.Parse("fe80::1"),
            IPAddress.Parse("fd00::1"),
            IPAddress.Parse("::1"),
            IPAddress.Parse("8.8.8.8"),
            IPAddress.Parse("2606:4700:4700::1111")
        ];

        var resolved = VpnDnsResolver.ResolveDnsAddresses("system", input);

        Assert.Equal(new[] { "8.8.8.8", "2606:4700:4700::1111" }, resolved);
    }

    [Theory]
    [InlineData("192.0.2.53")]
    [InlineData("192.88.99.1")]
    [InlineData("198.51.100.53")]
    [InlineData("203.0.113.53")]
    [InlineData("2001:db8::53")]
    [InlineData("2001:1::53")]
    [InlineData("2001:20::53")]
    [InlineData("2002::53")]
    [InlineData("3ffe::53")]
    [InlineData("3fff::53")]
    public void SystemProfileRejectsDocumentationAndSpecialUseResolvers(string address)
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            VpnDnsResolver.ResolveSystemDnsAddresses([IPAddress.Parse(address)]));

        Assert.Contains("публичные DNS", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SystemProfileDeduplicatesAndCapsResolverListAtEight()
    {
        var input = Enumerable.Range(1, 9)
            .Select(lastOctet => IPAddress.Parse($"8.8.8.{lastOctet}"))
            .Concat([IPAddress.Parse("8.8.8.1")]);

        var resolved = VpnDnsResolver.ResolveSystemDnsAddresses(input);

        Assert.Equal(8, resolved.Length);
        Assert.Equal(8, resolved.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [InlineData("cloudflare", "1.1.1.1", "1.0.0.1")]
    [InlineData("google", "8.8.8.8", "8.8.4.4")]
    [InlineData("quad9", "9.9.9.9", "149.112.112.112")]
    public void NamedDnsProfilesReturnExpectedResolvers(string profile, string first, string second)
    {
        Assert.Equal(new[] { first, second }, VpnDnsResolver.ResolveDnsAddresses(profile));
    }

    [Fact]
    public void CustomProfileAcceptsPrivateLanAndPublicIpv4AndIpv6Resolvers()
    {
        Assert.Equal(
            new[] { "192.168.1.1", "10.0.0.53", "2606:4700:4700::1111" },
            VpnDnsResolver.ResolveDnsAddresses(
                "custom", customDnsAddresses: "192.168.1.1, 10.0.0.53; 2606:4700:4700::1111"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("169.254.1.1")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    public void CustomProfileRejectsInvalidLoopbackAndLinkLocalResolvers(string address)
    {
        Assert.Throws<InvalidOperationException>(() =>
            VpnDnsResolver.ResolveDnsAddresses("custom", customDnsAddresses: address));
    }

    [Fact]
    public void CustomProfileDeduplicatesAndLimitsResolverCount()
    {
        Assert.Equal(
            new[] { "192.168.1.1" },
            VpnDnsResolver.ParseCustomDnsAddresses("192.168.1.1, 192.168.1.1"));

        Assert.Throws<InvalidOperationException>(() =>
            VpnDnsResolver.ParseCustomDnsAddresses(
                "192.168.1.1, 192.168.1.2, 192.168.1.3, 192.168.1.4, 192.168.1.5"));
    }

    [Fact]
    public void UnknownDnsProfileIsRejected()
    {
        Assert.Throws<InvalidOperationException>(() =>
            VpnDnsResolver.ResolveDnsAddresses("unknown"));
    }
}
