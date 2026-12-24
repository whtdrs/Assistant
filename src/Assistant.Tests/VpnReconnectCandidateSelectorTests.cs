using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnReconnectCandidateSelectorTests
{
    [Fact]
    public void ContainsSubscriptionServerDetectsRemovedPrimaryWhileRetainingActiveBackup()
    {
        var subscriptionId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var primary = Server("Primary", "vless://primary@example.com:443", subscriptionId.ToString("D"), 100);
        var activeBackup = Server("Backup", "vless://backup@example.com:443", subscriptionId.ToString("D"), 20);
        var refreshedServers = new[] { activeBackup };

        Assert.False(VpnReconnectCandidateSelector.ContainsSubscriptionServer(
            refreshedServers, primary, subscriptionId));
        Assert.True(VpnReconnectCandidateSelector.ContainsSubscriptionServer(
            refreshedServers, activeBackup, subscriptionId));
    }

    [Fact]
    public void ContainsSubscriptionServerRejectsEndpointFromAnotherSubscription()
    {
        var subscriptionId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var otherSubscriptionId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var server = Server("Server", "vless://server@example.com:443", subscriptionId.ToString("D"), 50);
        var foreign = Server("Foreign", server.Address, otherSubscriptionId.ToString("D"), 10);

        Assert.False(VpnReconnectCandidateSelector.ContainsSubscriptionServer(
            new[] { foreign }, server, subscriptionId));
    }

    [Fact]
    public void IsSameSubscriptionEndpointMatchesRefreshedServerInstancesByStableIdentity()
    {
        const string subscriptionId = "11111111-1111-1111-1111-111111111111";
        var connectedInstance = Server("Old name", "vless://backup@example.com:443", subscriptionId, 80);
        var refreshedInstance = Server("Updated name", "vless://backup@example.com:443", subscriptionId, 20);
        var foreignInstance = Server("Foreign", connectedInstance.Address,
            "22222222-2222-2222-2222-222222222222", 10);

        Assert.True(VpnReconnectCandidateSelector.IsSameSubscriptionEndpoint(
            connectedInstance, refreshedInstance));
        Assert.False(VpnReconnectCandidateSelector.IsSameSubscriptionEndpoint(
            connectedInstance, foreignInstance));
    }

    [Fact]
    public void IsSameSubscriptionEndpointSupportsStandaloneServersWithoutSubscriptionIds()
    {
        var first = Server("First", "vless://standalone@example.com:443", string.Empty, 50);
        var refreshed = Server("Renamed", first.Address, string.Empty, 30);

        Assert.True(VpnReconnectCandidateSelector.IsSameSubscriptionEndpoint(first, refreshed));
    }

    [Fact]
    public void SelectKeepsPrimaryFirstAndSortsSameSubscriptionBackupsByLatency()
    {
        const string subscriptionId = "11111111-1111-1111-1111-111111111111";
        var primary = Server("Primary", "vless://primary@example.com:443", subscriptionId, 180);
        var slow = Server("Slow", "vless://slow@example.com:443", subscriptionId, 250);
        var fast = Server("Fast", "vless://fast@example.com:443", subscriptionId, 35);
        var unknown = Server("Unknown", "vless://unknown@example.com:443", subscriptionId, null);

        var selected = VpnReconnectCandidateSelector.Select(
            primary,
            new[] { slow, unknown, fast, primary });

        Assert.Collection(selected,
            item => Assert.Same(primary, item),
            item => Assert.Same(fast, item),
            item => Assert.Same(slow, item),
            item => Assert.Same(unknown, item));
    }

    [Fact]
    public void SelectKeepsOriginalPrimaryFirstWhenBackupWasActiveInPreviousRecoveryCycle()
    {
        const string subscriptionId = "11111111-1111-1111-1111-111111111111";
        var originalPrimary = Server("Original primary", "vless://primary@example.com:443", subscriptionId, 120);
        var activeBackup = Server("Previously active backup", "vless://backup@example.com:443", subscriptionId, 15);
        var anotherBackup = Server("Another backup", "vless://other@example.com:443", subscriptionId, 40);

        // The engine retains originalPrimary separately from the currently active endpoint.
        var selected = VpnReconnectCandidateSelector.Select(
            originalPrimary, new[] { activeBackup, anotherBackup, originalPrimary });

        Assert.Collection(selected,
            item => Assert.Same(originalPrimary, item),
            item => Assert.Same(activeBackup, item),
            item => Assert.Same(anotherBackup, item));
    }

    [Fact]
    public void SelectExcludesServersFromOtherSubscriptions()
    {
        const string subscriptionId = "11111111-1111-1111-1111-111111111111";
        const string otherSubscriptionId = "22222222-2222-2222-2222-222222222222";
        var primary = Server("Primary", "vless://primary@example.com:443", subscriptionId, 80);
        var backup = Server("Backup", "vless://backup@example.com:443", subscriptionId, 40);
        var foreign = Server("Foreign", "vless://foreign@example.com:443", otherSubscriptionId, 5);

        var selected = VpnReconnectCandidateSelector.Select(primary, new[] { foreign, backup });

        Assert.Collection(selected,
            item => Assert.Same(primary, item),
            item => Assert.Same(backup, item));
    }

    [Fact]
    public void SelectDeduplicatesEndpointsAndRetainsPrimaryForLaterRecoveryCycles()
    {
        const string subscriptionId = "11111111-1111-1111-1111-111111111111";
        var primary = Server("Primary", "vless://primary@example.com:443", subscriptionId, 100);
        var primaryDuplicate = Server("Primary duplicate", "vless://primary@example.com:443", subscriptionId, 1);
        var backup = Server("Backup", "vless://backup@example.com:443", subscriptionId, 20);

        var selected = VpnReconnectCandidateSelector.Select(
            backup,
            new[] { primaryDuplicate, primary, backup });

        Assert.Collection(selected,
            item => Assert.Same(backup, item),
            item => Assert.Same(primaryDuplicate, item));
    }

    private static VpnServer Server(string name, string address, string subscriptionId, int? latency) =>
        new(name, address, "vless", subscriptionId) { LatencyMs = latency };
}
