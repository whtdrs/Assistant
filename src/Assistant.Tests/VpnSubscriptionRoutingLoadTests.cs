using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnSubscriptionRoutingLoadTests
{
    private const string SingBoxConfig = """
    {
      "outbounds": [
        {
          "type": "vless",
          "tag": "primary",
          "server": "proxy.example",
          "server_port": 443,
          "uuid": "d4c3b2a1-1111-2222-3333-0123456789ab"
        },
        { "type": "direct", "tag": "direct" },
        { "type": "block", "tag": "block" }
      ],
      "route": {
        "final": "primary",
        "rules": [
          { "action": "route", "domain_suffix": ["example.com"], "outbound": "direct" },
          { "action": "route", "domain": ["ads.example"], "outbound": "block" }
        ]
      }
    }
    """;

    [Fact]
    public async Task LoadWithRoutingReturnsServersAndNormalizedRules()
    {
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "routing", SingBoxConfig, "sing-box", DateTimeOffset.UtcNow);

        var result = await new VpnSubscriptionLoader().LoadWithRoutingAsync(subscription);

        var server = Assert.Single(result.Servers);
        Assert.Equal("VLESS", server.Protocol);
        Assert.Equal(2, result.RoutingRules.Count);
        Assert.Equal("example.com", result.RoutingRules[0].Value);
        Assert.Equal(VpnRoutingAction.Direct, result.RoutingRules[0].Action);
        Assert.Equal("ads.example", result.RoutingRules[1].Value);
        Assert.Equal(VpnRoutingAction.Block, result.RoutingRules[1].Action);
    }

    [Fact]
    public async Task LegacyLoadAsyncStillReturnsOnlyServersForRoutingSubscription()
    {
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "routing", SingBoxConfig, "sing-box", DateTimeOffset.UtcNow);

        var servers = await new VpnSubscriptionLoader().LoadAsync(subscription);

        Assert.Equal("VLESS", Assert.Single(servers).Protocol);
    }

    [Fact]
    public async Task PlainShareLinksReturnNoImportedRules()
    {
        const string link = "hysteria2://secret@example.com:443?sni=example.com";
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "plain", link, "link", DateTimeOffset.UtcNow);

        var result = await new VpnSubscriptionLoader().LoadWithRoutingAsync(subscription);

        Assert.Single(result.Servers);
        Assert.Empty(result.RoutingRules);
    }
}
