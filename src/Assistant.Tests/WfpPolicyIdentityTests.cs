using Assistant.Vpn.KillSwitch;
using Xunit;

namespace Assistant.Tests;

public sealed class WfpPolicyIdentityTests
{
    [Fact]
    public void ProviderSublayerAndFilterKeysAreUnique()
    {
        var keys = new[]
        {
            WfpPolicyIdentity.ProviderKey,
            WfpPolicyIdentity.SublayerKey,
            WfpPolicyIdentity.Ipv4BlockFilterKey,
            WfpPolicyIdentity.Ipv6BlockFilterKey,
            WfpPolicyIdentity.Ipv4BootstrapAllowFilterKey,
            WfpPolicyIdentity.Ipv6BootstrapAllowFilterKey
        };

        Assert.Equal(keys.Length, keys.Distinct().Count());
        Assert.All(keys, key => Assert.NotEqual(Guid.Empty, key));
    }

    [Fact]
    public void FilterKeySelectionIsSeparatedByAddressFamilyAndPurpose()
    {
        Assert.Equal(WfpPolicyIdentity.Ipv4BlockFilterKey,
            WfpPolicyIdentity.GetBlockFilterKey(isIpv6: false));
        Assert.Equal(WfpPolicyIdentity.Ipv6BlockFilterKey,
            WfpPolicyIdentity.GetBlockFilterKey(isIpv6: true));
        Assert.Equal(WfpPolicyIdentity.Ipv4BootstrapAllowFilterKey,
            WfpPolicyIdentity.GetBootstrapAllowFilterKey(isIpv6: false));
        Assert.Equal(WfpPolicyIdentity.Ipv6BootstrapAllowFilterKey,
            WfpPolicyIdentity.GetBootstrapAllowFilterKey(isIpv6: true));
    }

    [Fact]
    public void OwnershipCheckAcceptsOnlyKnownProductFilterKeys()
    {
        Assert.True(WfpPolicyIdentity.OwnsFilter(WfpPolicyIdentity.Ipv4BlockFilterKey));
        Assert.True(WfpPolicyIdentity.OwnsFilter(WfpPolicyIdentity.Ipv6BlockFilterKey));
        Assert.True(WfpPolicyIdentity.OwnsFilter(WfpPolicyIdentity.Ipv4BootstrapAllowFilterKey));
        Assert.True(WfpPolicyIdentity.OwnsFilter(WfpPolicyIdentity.Ipv6BootstrapAllowFilterKey));

        Assert.False(WfpPolicyIdentity.OwnsFilter(Guid.Empty));
        Assert.False(WfpPolicyIdentity.OwnsFilter(Guid.NewGuid()));
        Assert.False(WfpPolicyIdentity.OwnsFilter(WfpPolicyIdentity.ProviderKey));
        Assert.False(WfpPolicyIdentity.OwnsFilter(WfpPolicyIdentity.SublayerKey));
    }

    [Fact]
    public void EnumeratesOnlyStableAssistantOwnedFilterKeysForSafeCleanup()
    {
        var keys = WfpPolicyIdentity.GetAllOwnedFilterKeys();

        Assert.Equal(240, keys.Count);
        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.All(keys, key => Assert.True(WfpPolicyIdentity.OwnsFilter(key)));
        Assert.DoesNotContain(WfpPolicyIdentity.ProviderKey, keys);
        Assert.DoesNotContain(WfpPolicyIdentity.SublayerKey, keys);
    }


    [Fact]
    public void OwnsSeparateProtocolSpecificBootstrapFilterKeys()
    {
        var tcp = WfpPolicyIdentity.GetFilterKey(
            WfpAleLayer.AuthConnectV4, "bootstrap-tcp");
        var udp = WfpPolicyIdentity.GetFilterKey(
            WfpAleLayer.AuthConnectV4, "bootstrap-udp");

        Assert.NotEqual(tcp, udp);
        Assert.True(WfpPolicyIdentity.OwnsFilter(tcp));
        Assert.True(WfpPolicyIdentity.OwnsFilter(udp));
        Assert.False(WfpPolicyIdentity.IsDynamicFilterKey(tcp));
        Assert.False(WfpPolicyIdentity.IsDynamicFilterKey(udp));
    }

    [Fact]
    public void SeparatesDynamicTunnelKeysFromPersistentBaseKeys()
    {
        var dynamicKeys = WfpPolicyIdentity.GetDynamicFilterKeys();
        var persistentKeys = WfpPolicyIdentity.GetPersistentFilterKeys();

        Assert.Equal(136, dynamicKeys.Count);
        Assert.Equal(104, persistentKeys.Count);
        Assert.Empty(dynamicKeys.Intersect(persistentKeys));
        Assert.Equal(240, dynamicKeys.Concat(persistentKeys).Distinct().Count());
        Assert.All(dynamicKeys, key => Assert.True(WfpPolicyIdentity.IsDynamicFilterKey(key)));
        Assert.All(persistentKeys, key => Assert.False(WfpPolicyIdentity.IsDynamicFilterKey(key)));
    }

    [Fact]
    public void ServiceNameMatchesTheInstalledWindowsService() =>
        Assert.Equal("AssistantVpnKillSwitch", WfpPolicyIdentity.ServiceName);

    [Fact]
    public void PolicySchemaVersionStartsAtOne() =>
        Assert.Equal(1u, WfpPolicyIdentity.SchemaVersion);
}
