using System.Net;
using Assistant.Vpn.KillSwitch;
using Xunit;

namespace Assistant.Tests;

public sealed class WfpPolicyPlanBuilderTests
{
    private const ulong TunnelLuid = 0x12345678;
    private const string EnginePath = @"C:\Program Files\Assistant\Vpn\Engine\xray.exe";

    [Fact]
    public void BuildsBothAddressFamiliesAcrossAllFourAleLayers()
    {
        var plan = CreatePlan("1.1.1.1", VpnTransportProtocol.Tcp, 443);

        Assert.Equal(4, plan.Rules.Select(rule => rule.Layer).Distinct().Count());
        foreach (var layer in Enum.GetValues<WfpAleLayer>())
        {
            var rules = plan.Rules.Where(rule => rule.Layer == layer).ToArray();
            Assert.Contains(rules, rule => rule.PurposeIs("block-all"));
            Assert.Contains(rules, rule => rule.PurposeIs("tunnel"));
            Assert.Contains(rules, rule => rule.PurposeIs("loopback"));
            Assert.Contains(rules, rule => rule.PurposeIs("lan"));
        }
    }

    [Theory]
    [InlineData("1.1.1.1", VpnTransportProtocol.Tcp, 443, WfpAleLayer.AuthConnectV4)]
    [InlineData("2606:4700:4700::1111", VpnTransportProtocol.Udp, 51820, WfpAleLayer.AuthConnectV6)]
    public void BootstrapPermitIsNarrowAndOnlyOnTheMatchingConnectLayer(
        string address, VpnTransportProtocol protocol, int port, WfpAleLayer expectedLayer)
    {
        var plan = CreatePlan(address, protocol, port);
        var bootstrap = Assert.Single(plan.Rules.Where(rule => rule.PurposeIs("bootstrap")));

        Assert.Equal(expectedLayer, bootstrap.Layer);
        Assert.Equal(WfpFilterAction.Permit, bootstrap.Action);
        Assert.False(bootstrap.ClearActionRight);
        Assert.Contains(bootstrap.Conditions, condition =>
            condition.Field == WfpConditionField.ApplicationId &&
            condition.TextValue == EnginePath);
        Assert.Contains(bootstrap.Conditions, condition =>
            condition.Field == WfpConditionField.RemoteAddress &&
            condition.Address!.Equals(IPAddress.Parse(address)) &&
            condition.PrefixLength == IPAddress.Parse(address).GetAddressBytes().Length * 8);
        Assert.Contains(bootstrap.Conditions, condition =>
            condition.Field == WfpConditionField.IpProtocol && condition.NumericValue == (ulong)protocol);
        Assert.Contains(bootstrap.Conditions, condition =>
            condition.Field == WfpConditionField.RemotePort && condition.NumericValue == (ulong)port);
    }

    [Fact]
    public void NeverCreatesAnUnrestrictedEnginePermit()
    {
        var plan = CreatePlan("1.1.1.1", VpnTransportProtocol.Tcp, 443);

        Assert.DoesNotContain(plan.Rules, rule =>
            rule.Action == WfpFilterAction.Permit &&
            rule.Conditions.Any(condition => condition.Field == WfpConditionField.ApplicationId) &&
            rule.Conditions.Count == 1);
    }

    [Fact]
    public void TunnelPermitRequiresBothLocalAndEgressOrArrivalInterface()
    {
        var plan = CreatePlan("1.1.1.1", VpnTransportProtocol.Tcp, 443);

        foreach (var rule in plan.Rules.Where(rule => rule.PurposeIs("tunnel")))
        {
            Assert.Contains(rule.Conditions, condition =>
                condition.Field == WfpConditionField.LocalInterface &&
                condition.NumericValue == TunnelLuid);
            Assert.Contains(rule.Conditions, condition =>
                condition.Field == (rule.Layer is WfpAleLayer.AuthConnectV4 or WfpAleLayer.AuthConnectV6
                    ? WfpConditionField.NextHopInterface
                    : WfpConditionField.ArrivalInterface) &&
                condition.NumericValue == TunnelLuid);
        }
    }

    [Fact]
    public void Ipv6PolicyPreservesDhcpv6AndNeighborDiscovery()
    {
        var plan = CreatePlan("2606:4700:4700::1111", VpnTransportProtocol.Udp, 51820);

        Assert.Contains(plan.Rules, rule => rule.PurposeIs("dhcpv6") &&
            rule.Layer == WfpAleLayer.AuthConnectV6);
        Assert.Contains(plan.Rules, rule => rule.PurposeIs("ipv6-discovery") &&
            rule.Layer == WfpAleLayer.AuthRecvAcceptV6);
    }

    [Fact]
    public void RuleKeysAreDeterministicAndUnique()
    {
        var first = CreatePlan("1.1.1.1", VpnTransportProtocol.Tcp, 443);
        var second = CreatePlan("1.1.1.1", VpnTransportProtocol.Tcp, 443);

        Assert.Equal(first.Rules.Select(rule => rule.Key), second.Rules.Select(rule => rule.Key));
        Assert.Equal(first.Rules.Count, first.Rules.Select(rule => rule.Key).Distinct().Count());
        Assert.All(first.Rules, rule => Assert.True(WfpPolicyIdentity.OwnsFilter(rule.Key)));
    }

    [Fact]
    public void RejectsMissingTunnelInterface()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            WfpPolicyPlanBuilder.Create(0, EnginePath, Endpoint("1.1.1.1")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("xray.exe")]
    [InlineData(@"C:\Program Files\Assistant\xray.dll")]
    public void RejectsNonAbsoluteOrNonExecutableEnginePath(string path)
    {
        Assert.Throws<ArgumentException>(() =>
            WfpPolicyPlanBuilder.Create(TunnelLuid, path, Endpoint("1.1.1.1")));
    }

    private static WfpPolicyPlan CreatePlan(
        string address, VpnTransportProtocol protocol, int port) =>
        WfpPolicyPlanBuilder.Create(TunnelLuid, EnginePath,
            Endpoint(address, protocol, port));

    private static VpnBootstrapEndpoint Endpoint(
        string address, VpnTransportProtocol protocol = VpnTransportProtocol.Tcp, int port = 443)
    {
        Assert.True(VpnBootstrapEndpoint.TryCreate(address, protocol, port, out var endpoint));
        return endpoint!;
    }
}

internal static class WfpPolicyRuleTestExtensions
{
    public static bool PurposeIs(this WfpPolicyRule rule, string purpose) =>
        rule.Key == WfpPolicyIdentity.GetFilterKey(rule.Layer, purpose);
}
