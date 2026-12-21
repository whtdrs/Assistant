using System.Text;
using System.Text.Json;
using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class SingBoxIntegrationTests
{
    private readonly SingBoxConfigBuilder _builder = new();
    private readonly VpnSubscriptionLoader _loader = new();

    [Fact]
    public void Hysteria2LinkBuildsTlsVerifiedTunnelConfiguration()
    {
        const string link = "hysteria2://secret@example.com:443?sni=example.com&obfs=salamander&obfs-password=obfs-secret";

        using var document = JsonDocument.Parse(_builder.BuildTunnelConfig("HYSTERIA2", link));
        var root = document.RootElement;

        Assert.Equal("hysteria2", root.GetProperty("outbounds")[0].GetProperty("type").GetString());
        Assert.False(root.GetProperty("outbounds")[0].GetProperty("tls").GetProperty("insecure").GetBoolean());
        Assert.Equal("hijack", root.GetProperty("inbounds")[0].GetProperty("dns_mode").GetString());
        Assert.True(root.GetProperty("inbounds")[0].GetProperty("strict_route").GetBoolean());
    }

    [Fact]
    public void TuicLinkDisablesZeroRtt()
    {
        const string link = "tuic://d4c3b2a1-1111-2222-3333-0123456789ab:secret@example.com:443?sni=example.com";

        using var document = JsonDocument.Parse(_builder.BuildTunnelConfig("tuic", link));
        var outbound = document.RootElement.GetProperty("outbounds")[0];

        Assert.Equal("tuic", outbound.GetProperty("type").GetString());
        Assert.False(outbound.GetProperty("zero_rtt_handshake").GetBoolean());
        Assert.False(outbound.GetProperty("tls").GetProperty("insecure").GetBoolean());
    }

    [Fact]
    public void UnsupportedSecurityParametersAreRejected()
    {
        const string link = "hysteria2://secret@example.com:443?insecure=1";

        Assert.Throws<NotSupportedException>(() => _builder.BuildTunnelConfig("hysteria2", link));
    }

    [Theory]
    [InlineData("hysteria2://secret@example.com:443#Fast server", "HYSTERIA2")]
    [InlineData("hy2://secret@example.com:443#Fast server", "HY2")]
    [InlineData("tuic://d4c3b2a1-1111-2222-3333-0123456789ab:secret@example.com:443#Fast server", "TUIC")]
    public async Task SubscriptionLoaderAcceptsSingBoxShareLinks(string link, string expectedProtocol)
    {
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "test", link, "link", DateTimeOffset.UtcNow);

        var servers = await _loader.LoadAsync(subscription);

        var server = Assert.Single(servers);
        Assert.Equal(expectedProtocol, server.Protocol);
    }

    [Fact]
    public async Task SubscriptionLoaderAcceptsBase64EncodedSingBoxLinks()
    {
        const string payload = "hysteria2://secret@example.com:443#Fast server";
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "test", encoded, "base64", DateTimeOffset.UtcNow);

        var servers = await _loader.LoadAsync(subscription);

        Assert.Equal("HYSTERIA2", Assert.Single(servers).Protocol);
    }
}
