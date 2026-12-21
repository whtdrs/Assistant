using System.Text;
using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class SingBoxJsonImportTests
{
    private readonly VpnSubscriptionLoader _loader = new();

    [Fact]
    public async Task ImportsSupportedOutboundsFromSingBoxJson()
    {
        const string json = """
        {
          "outbounds": [
            { "type": "direct", "tag": "direct" },
            {
              "type": "vless",
              "tag": "VLESS TLS",
              "server": "vless.example",
              "server_port": 443,
              "uuid": "d4c3b2a1-1111-2222-3333-0123456789ab",
              "tls": { "enabled": true, "server_name": "vless.example", "alpn": ["h2", "http/1.1"] }
            },
            {
              "type": "hysteria2",
              "tag": "Hysteria",
              "server": "hy.example",
              "server_port": 443,
              "password": "dummy-password",
              "tls": { "enabled": true, "server_name": "hy.example" }
            },
            {
              "type": "tuic",
              "tag": "TUIC",
              "server": "tuic.example",
              "server_port": 443,
              "uuid": "d4c3b2a1-1111-2222-3333-0123456789ab",
              "password": "dummy-password",
              "tls": { "enabled": true, "server_name": "tuic.example" }
            }
          ]
        }
        """;

        var subscription = new VpnSubscription(Guid.NewGuid(), "json", json, "json", DateTimeOffset.UtcNow);
        var servers = await _loader.LoadAsync(subscription);

        Assert.Equal(3, servers.Count);
        Assert.Contains(servers, server => server.Protocol == "VLESS");
        Assert.Contains(servers, server => server.Protocol == "HYSTERIA2");
        Assert.Contains(servers, server => server.Protocol == "TUIC");
    }

    [Fact]
    public async Task ImportsBase64EncodedSingBoxJson()
    {
        const string json = """
        {
          "outbounds": [
            {
              "type": "trojan",
              "server": "trojan.example",
              "server_port": 443,
              "password": "dummy-password",
              "tls": { "enabled": true, "server_name": "trojan.example" }
            }
          ]
        }
        """;
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
        var subscription = new VpnSubscription(Guid.NewGuid(), "json", encoded, "base64", DateTimeOffset.UtcNow);

        var servers = await _loader.LoadAsync(subscription);

        var server = Assert.Single(servers);
        Assert.Equal("TROJAN", server.Protocol);
        Assert.StartsWith("trojan://", server.Address);
    }

    [Fact]
    public async Task RejectsSingBoxJsonWithTlsVerificationDisabled()
    {
        const string json = """
        {
          "outbounds": [
            {
              "type": "hysteria2",
              "server": "hy.example",
              "server_port": 443,
              "password": "dummy-password",
              "tls": { "enabled": true, "insecure": true }
            }
          ]
        }
        """;
        var subscription = new VpnSubscription(Guid.NewGuid(), "json", json, "json", DateTimeOffset.UtcNow);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _loader.LoadAsync(subscription));
        Assert.Contains("TLS", exception.Message);
    }

    [Fact]
    public async Task RejectsUnsupportedTransportInsteadOfSilentlyDroppingIt()
    {
        const string json = """
        {
          "outbounds": [
            {
              "type": "vless",
              "server": "vless.example",
              "server_port": 443,
              "uuid": "d4c3b2a1-1111-2222-3333-0123456789ab",
              "tls": { "enabled": true },
              "transport": { "type": "ws", "path": "/edge" }
            }
          ]
        }
        """;
        var subscription = new VpnSubscription(Guid.NewGuid(), "json", json, "json", DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<NotSupportedException>(() => _loader.LoadAsync(subscription));
    }

    [Fact]
    public async Task RejectsDuplicateJsonProperties()
    {
        const string json = """
        {
          "outbounds": [
            {
              "type": "trojan",
              "server": "one.example",
              "server": "two.example",
              "server_port": 443,
              "password": "dummy-password",
              "tls": { "enabled": true }
            }
          ]
        }
        """;
        var subscription = new VpnSubscription(Guid.NewGuid(), "json", json, "json", DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _loader.LoadAsync(subscription));
    }

    [Fact]
    public async Task RejectsUnsupportedOutboundOptionsInsteadOfIgnoringThem()
    {
        const string json = """
        {
          "outbounds": [
            {
              "type": "vless",
              "server": "vless.example",
              "server_port": 443,
              "uuid": "d4c3b2a1-1111-2222-3333-0123456789ab",
              "tls": { "enabled": true },
              "multiplex": { "enabled": true }
            }
          ]
        }
        """;
        var subscription = new VpnSubscription(Guid.NewGuid(), "json", json, "json", DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<NotSupportedException>(() => _loader.LoadAsync(subscription));
    }

    [Fact]
    public async Task RejectsMalformedSingBoxJson()
    {
        var subscription = new VpnSubscription(Guid.NewGuid(), "json", "{ \"outbounds\": [ }", "json", DateTimeOffset.UtcNow);
        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() => _loader.LoadAsync(subscription));
    }

    [Fact]
    public async Task RejectsTlsVerificationBypassEvenWhenTlsIsDisabled()
    {
        const string json = """
        {
          "outbounds": [
            {
              "type": "vless",
              "server": "vless.example",
              "server_port": 443,
              "uuid": "d4c3b2a1-1111-2222-3333-0123456789ab",
              "tls": { "enabled": false, "insecure": true }
            }
          ]
        }
        """;
        var subscription = new VpnSubscription(Guid.NewGuid(), "json", json, "json", DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _loader.LoadAsync(subscription));
    }

    [Fact]
    public async Task RejectsSupportedOutboundWithMissingServerInsteadOfSkippingIt()
    {
        const string json = """
        {
          "outbounds": [
            {
              "type": "vless",
              "tag": "broken",
              "server_port": 443,
              "uuid": "d4c3b2a1-1111-2222-3333-0123456789ab"
            },
            {
              "type": "trojan",
              "server": "trojan.example",
              "server_port": 443,
              "password": "dummy-password",
              "tls": { "enabled": true }
            }
          ]
        }
        """;
        var subscription = new VpnSubscription(Guid.NewGuid(), "json", json, "json", DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _loader.LoadAsync(subscription));
    }
}
