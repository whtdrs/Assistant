using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnRoutingRuleTests
{
    [Theory]
    [InlineData(VpnRoutingMatchType.Domain, "Example.COM.", "example.com")]
    [InlineData(VpnRoutingMatchType.DomainSuffix, "Sub.Example.COM", "sub.example.com")]
    [InlineData(VpnRoutingMatchType.ProcessName, "Telegram.EXE", "telegram.exe")]
    public void CreateNormalizesSupportedValues(
        VpnRoutingMatchType matchType,
        string input,
        string expected)
    {
        var rule = VpnRoutingRule.Create(matchType, input, VpnRoutingAction.Direct);

        Assert.Equal(expected, rule.Value);
        Assert.Equal(matchType, rule.MatchType);
        Assert.Equal(VpnRoutingAction.Direct, rule.Action);
    }

    [Theory]
    [InlineData(VpnRoutingMatchType.IpCidr, "192.0.2.0/24", "192.0.2.0/24")]
    [InlineData(VpnRoutingMatchType.IpCidr, "2001:db8::/32", "2001:db8::/32")]
    public void CreateAcceptsValidIpNetworks(
        VpnRoutingMatchType matchType,
        string input,
        string expected)
    {
        var rule = VpnRoutingRule.Create(matchType, input, VpnRoutingAction.Proxy);

        Assert.Equal(expected, rule.Value);
    }

    [Theory]
    [InlineData(VpnRoutingMatchType.Domain, "*.example.com")]
    [InlineData(VpnRoutingMatchType.Domain, "https://example.com")]
    [InlineData(VpnRoutingMatchType.Domain, "example.com..")]
    [InlineData(VpnRoutingMatchType.DomainSuffix, "example.com...")]
    [InlineData(VpnRoutingMatchType.DomainSuffix, "bad domain.example")]
    [InlineData(VpnRoutingMatchType.DomainKeyword, "bad\\nkeyword")]
    [InlineData(VpnRoutingMatchType.DomainKeyword, "wild*card")]
    [InlineData(VpnRoutingMatchType.ProcessName, "../telegram.exe")]
    [InlineData(VpnRoutingMatchType.ProcessName, "C:\\Apps\\telegram.exe")]
    [InlineData(VpnRoutingMatchType.ProcessName, "telegram")]
    public void CreateRejectsUnsafeOrMalformedValues(
        VpnRoutingMatchType matchType,
        string input)
    {
        Assert.Throws<ArgumentException>(() =>
            VpnRoutingRule.Create(matchType, input, VpnRoutingAction.Direct));
    }

    [Theory]
    [InlineData("192.0.2.0/33")]
    [InlineData("2001:db8::/129")]
    [InlineData("192.0.2.1")]
    [InlineData("not-an-ip/24")]
    [InlineData("192.0.2.0/-1")]
    public void CreateRejectsInvalidCidr(string input)
    {
        Assert.Throws<ArgumentException>(() =>
            VpnRoutingRule.Create(VpnRoutingMatchType.IpCidr, input, VpnRoutingAction.Block));
    }

    [Fact]
    public void CreateRejectsUnknownEnumValues()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VpnRoutingRule.Create((VpnRoutingMatchType)999, "example.com", VpnRoutingAction.Direct));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VpnRoutingRule.Create(VpnRoutingMatchType.Domain, "example.com", (VpnRoutingAction)999));
    }

    [Fact]
    public void CreatePreservesSupportedBlockAction()
    {
        var rule = VpnRoutingRule.Create(
            VpnRoutingMatchType.DomainSuffix, "ads.example", VpnRoutingAction.Block);

        Assert.Equal(VpnRoutingAction.Block, rule.Action);
        Assert.Equal("ads.example", rule.Value);
    }
}
