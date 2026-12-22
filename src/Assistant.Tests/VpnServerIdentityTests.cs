using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnServerIdentityTests
{
    [Fact]
    public void FingerprintIsStableAndDoesNotExposeTheServerLink()
    {
        const string address = "vless://d4c3b2a1-1111-2222-3333-0123456789ab@example.com:443?security=tls";

        var first = VpnServerIdentity.CreateFingerprint(address);
        var second = VpnServerIdentity.CreateFingerprint(address);

        Assert.Equal(first, second);
        Assert.Equal(64, first.Length);
        Assert.DoesNotContain("vless", first, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(address, first);
    }

    [Fact]
    public void DifferentServerLinksProduceDifferentFingerprints()
    {
        var first = VpnServerIdentity.CreateFingerprint("vless://first@example.com:443");
        var second = VpnServerIdentity.CreateFingerprint("vless://second@example.com:443");

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void EmptyServerLinkIsRejected()
    {
        Assert.Throws<ArgumentException>(() => VpnServerIdentity.CreateFingerprint(" "));
    }

    [Fact]
    public void SavedServerIsResolvedOnlyWithinTheOriginalSubscription()
    {
        var subscriptionId = Guid.NewGuid();
        const string address = "vless://d4c3b2a1-1111-2222-3333-0123456789ab@example.com:443";
        var server = new VpnServer("Primary", address, "VLESS", subscriptionId.ToString("D"));
        var subscription = new VpnSubscription(
            subscriptionId, "Primary feed", "https://feed.example/sub", "HTTPS",
            DateTimeOffset.UtcNow, Servers: [server]);

        var result = VpnServerIdentity.FindServer(
            [subscription], subscriptionId, VpnServerIdentity.CreateFingerprint(address));

        Assert.Equal(server, result);
    }

    [Fact]
    public void SavedServerSelectionSurvivesRefreshWhenTheSameLinkRemains()
    {
        var subscriptionId = Guid.NewGuid();
        const string address = "vless://d4c3b2a1-1111-2222-3333-0123456789ab@example.com:443";
        var refreshedServer = new VpnServer(
            "Renamed server", address, "VLESS", subscriptionId.ToString("D"));
        var refreshedSubscription = new VpnSubscription(
            subscriptionId, "Primary feed", "https://feed.example/sub", "HTTPS",
            DateTimeOffset.UtcNow, Servers: [refreshedServer]);

        var result = VpnServerIdentity.FindServer(
            [refreshedSubscription], subscriptionId, VpnServerIdentity.CreateFingerprint(address));

        Assert.Same(refreshedServer, result);
    }

    [Fact]
    public void SavedServerSelectionIsNotRestoredWhenRefreshRemovesTheLink()
    {
        var subscriptionId = Guid.NewGuid();
        const string removedAddress = "vless://d4c3b2a1-1111-2222-3333-0123456789ab@example.com:443";
        var replacement = new VpnServer(
            "Replacement", "vless://other@example.com:443", "VLESS", subscriptionId.ToString("D"));
        var refreshedSubscription = new VpnSubscription(
            subscriptionId, "Primary feed", "https://feed.example/sub", "HTTPS",
            DateTimeOffset.UtcNow, Servers: [replacement]);

        var result = VpnServerIdentity.FindServer(
            [refreshedSubscription], subscriptionId, VpnServerIdentity.CreateFingerprint(removedAddress));

        Assert.Null(result);
    }

    [Fact]
    public void SavedServerIsNotResolvedWhenSubscriptionChanges()
    {
        var subscriptionId = Guid.NewGuid();
        var differentSubscriptionId = Guid.NewGuid();
        const string address = "vless://d4c3b2a1-1111-2222-3333-0123456789ab@example.com:443";
        var server = new VpnServer("Primary", address, "VLESS", differentSubscriptionId.ToString("D"));
        var subscription = new VpnSubscription(
            subscriptionId, "Primary feed", "https://feed.example/sub", "HTTPS",
            DateTimeOffset.UtcNow, Servers: [server]);

        var result = VpnServerIdentity.FindServer(
            [subscription], subscriptionId, VpnServerIdentity.CreateFingerprint(address));

        Assert.Null(result);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-fingerprint")]
    [InlineData("000000000000000000000000000000000000000000000000000000000000000g")]
    public void InvalidFingerprintDoesNotResolveServer(string fingerprint)
    {
        var result = VpnServerIdentity.FindServer([], Guid.NewGuid(), fingerprint);

        Assert.Null(result);
    }
}
