using System.Net;
using Assistant.Vpn.KillSwitch;
using Xunit;

namespace Assistant.Tests;

public sealed class WfpPolicyPlanBuilderTests
{
    private const ulong TunnelLuid = 0x12345678;
    private const string EnginePath = @"C:\Program Files\Assistant\Vpn\Engine\xray.exe";


    [Fact]
    public void BasePolicyCanBeCreatedBeforeTheTunnelInterfaceExists()
    {
        var basePlan = WfpPolicyPlanBuilder.CreateBase(
            EnginePath, Endpoint("1.1.1.1"));
        var connectedPlan = CreatePlan("1.1.1.1", VpnTransportProtocol.Tcp, 443);
        var expectedBaseRules = connectedPlan.Rules.Where(rule => rule.Persistent).ToArray();

        Assert.Equal(0ul, basePlan.TunnelLuid);
        Assert.All(basePlan.Rules, rule => Assert.True(rule.Persistent));
        Assert.Equal(expectedBaseRules.Select(rule => rule.Key), basePlan.Rules.Select(rule => rule.Key));
        for (var index = 0; index < expectedBaseRules.Length; index++)
        {
            Assert.Equal(expectedBaseRules[index].Purpose, basePlan.Rules[index].Purpose);
            Assert.True(expectedBaseRules[index].Conditions.SequenceEqual(basePlan.Rules[index].Conditions));
        }
    }

    [Fact]
    public void BuildsBothAddressFamiliesAcrossAllFourAleLayers()
    {
        var plan = CreatePlan("1.1.1.1", VpnTransportProtocol.Tcp, 443);

        Assert.Equal(4, plan.Rules.Select(rule => rule.Layer).Distinct().Count());
        foreach (var layer in Enum.GetValues<WfpAleLayer>())
        {
            var rules = plan.Rules.Where(rule => rule.Layer == layer).ToArray();
            Assert.Contains(rules, rule => rule.Purpose == "block-all");
            Assert.Contains(rules, rule => rule.Purpose == "tunnel");
            Assert.Contains(rules, rule => rule.Purpose == "tunnel-reauth");
            Assert.Contains(rules, rule => rule.Purpose == "loopback");
            var isIpv6 = layer is WfpAleLayer.AuthConnectV6 or WfpAleLayer.AuthRecvAcceptV6;
            Assert.Equal(isIpv6 ? 0 : 6,
                rules.Count(rule => rule.Purpose.StartsWith("lan-v4-", StringComparison.Ordinal)));
            Assert.Equal(isIpv6 ? 3 : 0,
                rules.Count(rule => rule.Purpose.StartsWith("lan-v6-", StringComparison.Ordinal)));
        }
    }

    [Theory]
    [InlineData("1.1.1.1", VpnTransportProtocol.Tcp, 443,
        WfpAleLayer.AuthConnectV4, WfpAleLayer.AuthRecvAcceptV4)]
    [InlineData("2606:4700:4700::1111", VpnTransportProtocol.Udp, 51820,
        WfpAleLayer.AuthConnectV6, WfpAleLayer.AuthRecvAcceptV6)]
    public void BootstrapPermitIsNarrowOnOutboundAndInboundAleLayers(
        string address, VpnTransportProtocol protocol, int port,
        WfpAleLayer expectedConnectLayer, WfpAleLayer expectedReceiveLayer)
    {
        var plan = CreatePlan(address, protocol, port);
        var bootstraps = plan.Rules.Where(rule =>
            rule.Purpose is "bootstrap-tcp" or "bootstrap-udp").ToArray();

        Assert.Single(bootstraps);
        Assert.Equal(expectedConnectLayer, bootstraps[0].Layer);
        Assert.NotEqual(expectedReceiveLayer, bootstraps[0].Layer);
        foreach (var bootstrap in bootstraps)
        {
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
                condition.Field == WfpConditionField.IpProtocol &&
                condition.NumericValue == (ulong)protocol);
            Assert.Contains(bootstrap.Conditions, condition =>
                condition.Field == WfpConditionField.RemotePort &&
                condition.NumericValue == (ulong)port);
        }
    }

    [Fact]
    public void DhcpExceptionsOnlyAuthorizeClientInitiatedFlows()
    {
        var plan = CreatePlan("1.1.1.1", VpnTransportProtocol.Tcp, 443);

        Assert.Contains(plan.Rules, rule =>
            rule.Purpose == "dhcp" &&
            rule.Layer == WfpAleLayer.AuthConnectV4 &&
            rule.Conditions.Any(condition => condition.Field == WfpConditionField.LocalPort &&
                condition.NumericValue == 68) &&
            rule.Conditions.Any(condition => condition.Field == WfpConditionField.RemotePort &&
                condition.NumericValue == 67) &&
            rule.Conditions.Any(condition => condition.Field == WfpConditionField.RemoteAddress &&
                condition.Address!.Equals(IPAddress.Broadcast) &&
                condition.PrefixLength == 32));
        Assert.DoesNotContain(plan.Rules, rule =>
            rule.Purpose == "dhcp" && rule.Layer == WfpAleLayer.AuthRecvAcceptV4);
    }

    [Fact]
    public void TcpAndUdpBootstrapPermitIsBoundToApplicationAddressAndPort()
    {
        var plan = CreatePlan("1.1.1.1", VpnTransportProtocol.TcpAndUdp, 8388);
        var bootstraps = plan.Rules.Where(rule =>
            rule.Purpose is "bootstrap-tcp" or "bootstrap-udp").ToArray();

        Assert.Equal(2, bootstraps.Length);
        Assert.Contains(bootstraps, rule => rule.Purpose == "bootstrap-tcp" &&
            rule.Conditions.Any(condition => condition.Field == WfpConditionField.IpProtocol &&
                condition.NumericValue == (ulong)VpnTransportProtocol.Tcp));
        Assert.Contains(bootstraps, rule => rule.Purpose == "bootstrap-udp" &&
            rule.Conditions.Any(condition => condition.Field == WfpConditionField.IpProtocol &&
                condition.NumericValue == (ulong)VpnTransportProtocol.Udp));
        Assert.All(bootstraps, rule =>
        {
            Assert.Contains(rule.Conditions, condition => condition.Field == WfpConditionField.ApplicationId);
            Assert.Contains(rule.Conditions, condition => condition.Field == WfpConditionField.RemoteAddress);
            Assert.Contains(rule.Conditions, condition =>
                condition.Field == WfpConditionField.RemotePort && condition.NumericValue == 8388);
        });
    }


    [Fact]
    public void OnlyTunnelInterfacePermitsAreDynamic()
    {
        var plan = CreatePlan("1.1.1.1", VpnTransportProtocol.Tcp, 443);

        Assert.All(plan.Rules, rule =>
            Assert.Equal(
                rule.Purpose is not ("tunnel" or "tunnel-reauth"),
                rule.Persistent));
        Assert.Equal(8, plan.Rules.Count(rule => !rule.Persistent));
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
    public void TunnelPermitRequiresLuidAndExactLocalTunnelAddress()
    {
        var plan = CreatePlan("1.1.1.1", VpnTransportProtocol.Tcp, 443);

        foreach (var rule in plan.Rules.Where(rule => rule.Purpose == "tunnel"))
        {
            Assert.Contains(rule.Conditions, condition =>
                condition.Field == WfpConditionField.LocalInterface &&
                condition.NumericValue == TunnelLuid);
            Assert.Contains(rule.Conditions, condition =>
                condition.Field == WfpConditionField.LocalAddress &&
                condition.PrefixLength == condition.Address!.GetAddressBytes().Length * 8 &&
                (condition.Address.Equals(IPAddress.Parse("172.19.0.1")) ||
                 condition.Address.Equals(IPAddress.Parse("fdfe:dcba:9876::1"))));
            Assert.Contains(rule.Conditions, condition =>
                condition.Field == (rule.Layer is WfpAleLayer.AuthConnectV4 or WfpAleLayer.AuthConnectV6
                    ? WfpConditionField.NextHopInterface
                    : WfpConditionField.ArrivalInterface) &&
                condition.NumericValue == TunnelLuid);
        }
    }


    [Fact]
    public void RejectsLinkLocalIpv4AddressForExternalTunnelPermits()
    {
        Assert.Throws<ArgumentException>(() =>
            WfpPolicyPlanBuilder.Create(
                TunnelLuid,
                EnginePath,
                Endpoint("1.1.1.1"),
                new[]
                {
                    IPAddress.Parse("169.254.10.20"),
                    IPAddress.Parse("fd77:77::2")
                }));
    }

    [Fact]
    public void BindsTun2ProxyPermitsToItsVerifiedRuntimeAddresses()
    {
        var addresses = new[]
        {
            IPAddress.Parse("10.77.0.2"),
            IPAddress.Parse("fd77:77::2")
        };
        var plan = WfpPolicyPlanBuilder.Create(
            TunnelLuid, EnginePath, Endpoint("1.1.1.1"), addresses);

        WfpFilterInstaller.ValidatePlan(plan);
        var dynamicRules = plan.Rules.Where(rule => !rule.Persistent).ToArray();
        Assert.Equal(8, dynamicRules.Length);
        Assert.All(dynamicRules, rule =>
        {
            Assert.True(WfpPolicyIdentity.OwnsFilter(rule.Key));
            Assert.Contains(rule.Conditions, condition =>
                condition.Field == WfpConditionField.LocalAddress &&
                condition.Address is not null &&
                addresses.Contains(condition.Address));
        });
        Assert.DoesNotContain(dynamicRules, rule =>
            rule.Conditions.Any(condition =>
                condition.Field == WfpConditionField.LocalAddress &&
                (condition.Address!.Equals(IPAddress.Parse("172.19.0.1")) ||
                 condition.Address.Equals(IPAddress.Parse("fdfe:dcba:9876::1")))));
        Assert.Equal(8, dynamicRules.Select(rule => rule.Key).Distinct().Count());
        Assert.All(dynamicRules, rule =>
            Assert.Contains(rule.Key, WfpPolicyIdentity.GetDynamicFilterKeys()));
    }

    [Fact]
    public void TunnelReauthorizationUsesOppositeDirectionInterfaceAndExplicitFlag()
    {
        var plan = CreatePlan("1.1.1.1", VpnTransportProtocol.Tcp, 443);

        foreach (var rule in plan.Rules.Where(rule => rule.Purpose == "tunnel-reauth"))
        {
            var isConnect = rule.Layer is WfpAleLayer.AuthConnectV4 or WfpAleLayer.AuthConnectV6;
            Assert.Contains(rule.Conditions, condition =>
                condition.Field == WfpConditionField.Flags &&
                condition.Match == WfpConditionMatch.AllSet &&
                condition.NumericValue == 4);
            Assert.Contains(rule.Conditions, condition =>
                condition.Field == (isConnect
                    ? WfpConditionField.ArrivalInterface
                    : WfpConditionField.NextHopInterface) &&
                condition.NumericValue == TunnelLuid);
            Assert.DoesNotContain(rule.Conditions, condition =>
                condition.Field == (isConnect
                    ? WfpConditionField.NextHopInterface
                    : WfpConditionField.ArrivalInterface));
        }
    }

    [Fact]
    public void LanPrefixesAreSeparateOrAlternativesNotAnImpossibleAndSet()
    {
        var plan = CreatePlan("1.1.1.1", VpnTransportProtocol.Tcp, 443);
        var outboundV4 = plan.Rules.Where(rule =>
            rule.Layer == WfpAleLayer.AuthConnectV4 &&
            rule.Purpose.StartsWith("lan-v4-", StringComparison.Ordinal)).ToArray();

        Assert.Equal(6, outboundV4.Length);
        Assert.All(outboundV4, rule =>
            Assert.Single(rule.Conditions, condition =>
                condition.Field == WfpConditionField.RemoteAddress));
        Assert.Contains(outboundV4, rule =>
            rule.Conditions[0].Address!.Equals(IPAddress.Parse("10.0.0.0")));
    }

    [Fact]
    public void Ipv6PolicyUsesMulticastAndLinkLocalPrefixesForNeighborDiscovery()
    {
        var plan = CreatePlan("2606:4700:4700::1111", VpnTransportProtocol.Udp, 51820);

        Assert.Contains(plan.Rules, rule => rule.Purpose == "dhcpv6" &&
            rule.Layer == WfpAleLayer.AuthConnectV6 &&
            rule.Conditions.Any(condition => condition.Field == WfpConditionField.RemoteAddress &&
                condition.Address!.Equals(IPAddress.Parse("ff02::1:2"))));
        Assert.DoesNotContain(plan.Rules, rule =>
            rule.Purpose.StartsWith("ipv6-discovery-", StringComparison.Ordinal));
        foreach (var layer in new[] { WfpAleLayer.AuthConnectV6, WfpAleLayer.AuthRecvAcceptV6 })
        {
            Assert.Contains(plan.Rules, rule =>
                rule.Layer == layer && rule.Purpose == "lan-v6-1" &&
                rule.Conditions.Single().Address!.Equals(IPAddress.Parse("fe80::")));
            Assert.Contains(plan.Rules, rule =>
                rule.Layer == layer && rule.Purpose == "lan-v6-2" &&
                rule.Conditions.Single().Address!.Equals(IPAddress.Parse("ff00::")));
        }

        Assert.DoesNotContain(plan.Rules, rule =>
            rule.Layer == WfpAleLayer.AuthRecvAcceptV6 && rule.Purpose == "dhcpv6");
    }

    [Fact]
    public void PermitExceptionsRemainSubjectToWindowsFirewallPolicy()
    {
        var plan = CreatePlan("1.1.1.1", VpnTransportProtocol.Tcp, 443);

        Assert.All(plan.Rules, rule => Assert.False(rule.ClearActionRight));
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
