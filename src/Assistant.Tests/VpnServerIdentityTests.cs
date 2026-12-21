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
}
