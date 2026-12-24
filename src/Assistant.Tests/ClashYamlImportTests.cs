using System.Text;
using System.Text.Json;
using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class ClashYamlImportTests
{
    private readonly VpnSubscriptionLoader _loader = new();

    [Fact]
    public async Task ImportsSupportedClashProxyTypes()
    {
        const string yaml = """
        proxies:
          - name: VLESS WS
            type: vless
            server: vless.example
            port: 443
            uuid: d4c3b2a1-1111-2222-3333-0123456789ab
            tls: true
            servername: vless.example
            network: ws
            ws-opts:
              path: /edge
              headers:
                Host: cdn.example
          - name: VMess TCP
            type: vmess
            server: vmess.example
            port: 443
            uuid: d4c3b2a1-1111-2222-3333-0123456789ab
            alterId: 0
            cipher: auto
            tls: true
          - name: Trojan
            type: trojan
            server: trojan.example
            port: 443
            password: dummy-password
            tls: true
          - name: Shadowsocks
            type: ss
            server: ss.example
            port: 8388
            cipher: aes-256-gcm
            password: dummy-password
          - name: Hysteria2
            type: hysteria2
            server: hy.example
            port: 443
            password: dummy-password
            sni: hy.example
            obfs: salamander
            obfs-password: dummy-obfs
          - name: TUIC
            type: tuic
            server: tuic.example
            port: 443
            uuid: d4c3b2a1-1111-2222-3333-0123456789ab
            password: dummy-password
            sni: tuic.example
            congestion-controller: bbr
            udp-relay-mode: native
        """;

        var subscription = new VpnSubscription(Guid.NewGuid(), "clash", yaml, "yaml", DateTimeOffset.UtcNow);
        var servers = await _loader.LoadAsync(subscription);

        Assert.Equal(6, servers.Count);
        Assert.Contains(servers, server => server.Protocol == "VLESS" && server.Address.Contains("type=ws"));
        Assert.Contains(servers, server => server.Protocol == "VMESS");
        Assert.Contains(servers, server => server.Protocol == "TROJAN");
        Assert.Contains(servers, server => server.Protocol == "SS");
        Assert.Contains(servers, server => server.Protocol == "HYSTERIA2");
        Assert.Contains(servers, server => server.Protocol == "TUIC");
    }

    [Fact]
    public async Task RejectsClashRoutingInsteadOfSilentlyDroppingRules()
    {
        const string yaml = """
        proxies:
          - type: trojan
            server: trojan.example
            port: 443
            password: dummy-password
            tls: true
        proxy-groups:
          - name: Auto
            type: select
            proxies: [DIRECT, trojan.example]
        rules:
          - DOMAIN-SUFFIX,example.com,Auto
        """;
        var subscription = new VpnSubscription(Guid.NewGuid(), "clash-routing", yaml, "yaml", DateTimeOffset.UtcNow);

        var exception = await Assert.ThrowsAsync<NotSupportedException>(() => _loader.LoadAsync(subscription));
        Assert.Contains("маршрутизации", exception.Message);
    }

    [Fact]
    public async Task ImportsBase64EncodedClashYaml()
    {
        const string yaml = """
        proxies:
          - name: Trojan
            type: trojan
            server: trojan.example
            port: 443
            password: dummy-password
            tls: true
        """;
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(yaml));
        var subscription = new VpnSubscription(Guid.NewGuid(), "clash", encoded, "base64", DateTimeOffset.UtcNow);

        var server = Assert.Single(await _loader.LoadAsync(subscription));
        Assert.Equal("TROJAN", server.Protocol);
    }

    [Fact]
    public async Task RejectsClashWithTlsVerificationDisabled()
    {
        const string yaml = """
        proxies:
          - name: Trojan
            type: trojan
            server: trojan.example
            port: 443
            password: dummy-password
            tls: true
            skip-cert-verify: true
        """;
        var subscription = new VpnSubscription(Guid.NewGuid(), "clash", yaml, "yaml", DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _loader.LoadAsync(subscription));
    }

    [Fact]
    public async Task RejectsUnsupportedClashProxyOptions()
    {
        const string yaml = """
        proxies:
          - name: Trojan
            type: trojan
            server: trojan.example
            port: 443
            password: dummy-password
            tls: true
            plugin: custom-plugin
        """;
        var subscription = new VpnSubscription(Guid.NewGuid(), "clash", yaml, "yaml", DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<NotSupportedException>(() => _loader.LoadAsync(subscription));
    }

    [Fact]
    public async Task RejectsInvalidClashProxyAddress()
    {
        const string yaml = """
        proxies:
          - name: Trojan
            type: trojan
            server: attacker.example/path@host
            port: 443
            password: dummy-password
            tls: true
        """;
        var subscription = new VpnSubscription(Guid.NewGuid(), "clash", yaml, "yaml", DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _loader.LoadAsync(subscription));
    }

    [Fact]
    public async Task RejectsVmessTransportOptionsThatDoNotMatchNetwork()
    {
        const string yaml = """
        proxies:
          - name: VMess TCP
            type: vmess
            server: vmess.example
            port: 443
            uuid: d4c3b2a1-1111-2222-3333-0123456789ab
            alterId: 0
            network: tcp
            ws-opts:
              path: /ignored
        """;
        var subscription = new VpnSubscription(Guid.NewGuid(), "clash", yaml, "yaml", DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _loader.LoadAsync(subscription));
    }

    [Fact]
    public async Task RejectsDuplicateProxyKeys()
    {
        const string yaml = """
        proxies:
          - name: Trojan
            type: trojan
            server: first.example
            server: second.example
            port: 443
            password: dummy-password
            tls: true
        """;
        var subscription = new VpnSubscription(Guid.NewGuid(), "clash", yaml, "yaml", DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _loader.LoadAsync(subscription));
    }

    [Fact]
    public async Task RejectsDuplicateNestedTransportKeys()
    {
        const string yaml = """
        proxies:
          - name: VLESS WS
            type: vless
            server: vless.example
            port: 443
            uuid: d4c3b2a1-1111-2222-3333-0123456789ab
            network: ws
            ws-opts:
              path: /first
              path: /second
        """;
        var subscription = new VpnSubscription(Guid.NewGuid(), "clash", yaml, "yaml", DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _loader.LoadAsync(subscription));
    }

    [Fact]
    public async Task ImportedClashServersBuildValidEngineConfigurations()
    {
        const string yaml = """
        proxies:
          - type: vless
            server: vless.example
            port: 443
            uuid: d4c3b2a1-1111-2222-3333-0123456789ab
            tls: true
          - type: vmess
            server: vmess.example
            port: 443
            uuid: d4c3b2a1-1111-2222-3333-0123456789ab
            alterId: 0
            tls: true
          - type: trojan
            server: trojan.example
            port: 443
            password: dummy-password
            tls: true
          - type: ss
            server: ss.example
            port: 8388
            cipher: aes-256-gcm
            password: dummy-password
          - type: hysteria2
            server: hy.example
            port: 443
            password: dummy-password
            sni: hy.example
          - type: tuic
            server: tuic.example
            port: 443
            uuid: d4c3b2a1-1111-2222-3333-0123456789ab
            password: dummy-password
            sni: tuic.example
        """;
        var subscription = new VpnSubscription(Guid.NewGuid(), "clash", yaml, "yaml", DateTimeOffset.UtcNow);
        var servers = await _loader.LoadAsync(subscription);
        Assert.Equal(6, servers.Count);

        foreach (var server in servers)
        {
            var config = server.Protocol is "HYSTERIA2" or "TUIC"
                ? new SingBoxConfigBuilder().BuildTunnelConfig(server.Protocol, server.Address)
                : new XrayConfigBuilder().BuildTunnelConfig(server.Protocol, server.Address);
            using var document = JsonDocument.Parse(config);
            Assert.True(document.RootElement.GetProperty("outbounds").GetArrayLength() >= 1);
        }
    }

    [Fact]
    public async Task ClashWebSocketTransportFieldsSurviveConversionIntoXrayConfig()
    {
        const string yaml = """
        proxies:
          - name: VLESS WS
            type: vless
            server: vless.example
            port: 443
            uuid: d4c3b2a1-1111-2222-3333-0123456789ab
            tls: true
            servername: tls.example
            network: ws
            ws-opts:
              path: /gateway
              headers:
                Host: cdn.example
        """;
        var subscription = new VpnSubscription(Guid.NewGuid(), "clash", yaml, "yaml", DateTimeOffset.UtcNow);
        var server = Assert.Single(await _loader.LoadAsync(subscription));
        using var document = JsonDocument.Parse(
            new XrayConfigBuilder().BuildTunnelConfig(server.Protocol, server.Address));
        var stream = document.RootElement.GetProperty("outbounds")[0].GetProperty("streamSettings");
        Assert.Equal("tls.example", stream.GetProperty("tlsSettings").GetProperty("serverName").GetString());
        var websocket = stream.GetProperty("wsSettings");
        Assert.Equal("/gateway", websocket.GetProperty("path").GetString());
        Assert.Equal("cdn.example", websocket.GetProperty("headers").GetProperty("Host").GetString());
    }

    [Fact]
    public async Task RejectsClashRealityWithoutRequiredServerNameAndFingerprint()
    {
        const string yaml = """
        proxies:
          - name: VLESS REALITY
            type: vless
            server: reality.example
            port: 443
            uuid: d4c3b2a1-1111-2222-3333-0123456789ab
            tls: true
            reality-opts:
              public-key: AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=
        """;
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "incomplete-reality", yaml, "yaml", DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _loader.LoadAsync(subscription));
    }

    [Fact]
    public async Task ImportsCompleteClashRealityAndBuildsValidXrayConfiguration()
    {
        const string yaml = """
        proxies:
          - name: VLESS REALITY
            type: vless
            server: reality.example
            port: 443
            uuid: d4c3b2a1-1111-2222-3333-0123456789ab
            tls: true
            servername: www.example.com
            client-fingerprint: chrome
            reality-opts:
              public-key: AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=
              short-id: 01234567
        """;
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "complete-reality", yaml, "yaml", DateTimeOffset.UtcNow);

        var server = Assert.Single(await _loader.LoadAsync(subscription));
        using var document = JsonDocument.Parse(
            new XrayConfigBuilder().BuildTunnelConfig(server.Protocol, server.Address));
        var reality = document.RootElement.GetProperty("outbounds")[0]
            .GetProperty("streamSettings").GetProperty("realitySettings");
        Assert.Equal("www.example.com", reality.GetProperty("serverName").GetString());
        Assert.Equal("chrome", reality.GetProperty("fingerprint").GetString());
    }

    [Theory]
    [InlineData("not-a-public-key", "chrome")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=", "unknown-fingerprint")]
    public async Task RejectsClashRealityWithInvalidKeyOrFingerprint(string publicKey, string fingerprint)
    {
        var yaml = $$"""
        proxies:
          - name: VLESS REALITY
            type: vless
            server: reality.example
            port: 443
            uuid: d4c3b2a1-1111-2222-3333-0123456789ab
            tls: true
            servername: www.example.com
            client-fingerprint: {{fingerprint}}
            reality-opts:
              public-key: {{publicKey}}
        """;
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "invalid-reality", yaml, "yaml", DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _loader.LoadAsync(subscription));
    }

    [Fact]
    public async Task RejectsCyclicYamlAliasesWithoutRecursiveTraversal()
    {
        const string yaml = "proxies: &proxies [*proxies]";
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "cyclic-alias", yaml, "yaml", DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<NotSupportedException>(() => _loader.LoadAsync(subscription));
    }


    [Fact]
    public async Task AllowsSharedNonCyclicClashYamlAliases()
    {
        const string yaml = """
        proxy: &shared
          name: Shared Trojan
          type: trojan
          server: trojan.example
          port: 443
          password: dummy-password
          tls: true
        proxies:
          - *shared
          - *shared
        """;
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "shared-alias", yaml, "yaml", DateTimeOffset.UtcNow);

        var servers = await _loader.LoadAsync(subscription);

        Assert.Equal(2, servers.Count);
        Assert.All(servers, server => Assert.Equal("TROJAN", server.Protocol));
    }

    [Fact]
    public async Task ImportsSafeClashDirectAndRejectRules()
    {
        const string yaml = """
        proxies:
          - name: Primary
            type: trojan
            server: trojan.example
            port: 443
            password: dummy-password
            tls: true
        rules:
          - DOMAIN,example.com,DIRECT
          - DOMAIN-SUFFIX,ads.example,REJECT
          - IP-CIDR,192.0.2.0/24,DIRECT
          - MATCH,Primary
        """;
        var subscription = new VpnSubscription(Guid.NewGuid(), "clash-routing", yaml, "yaml", DateTimeOffset.UtcNow);

        var result = await _loader.LoadWithRoutingAsync(subscription);

        Assert.Single(result.Servers);
        Assert.Equal(3, result.RoutingRules.Count);
        Assert.Equal(VpnRoutingMatchType.Domain, result.RoutingRules[0].MatchType);
        Assert.Equal(VpnRoutingAction.Direct, result.RoutingRules[0].Action);
        Assert.Equal(VpnRoutingAction.Block, result.RoutingRules[1].Action);
        Assert.Equal(VpnRoutingMatchType.IpCidr, result.RoutingRules[2].MatchType);
    }

    [Fact]
    public async Task ImportsClashProxyTargetWhenItIsTheOnlyProxy()
    {
        const string yaml = """
        proxies:
          - name: Primary
            type: trojan
            server: trojan.example
            port: 443
            password: dummy-password
            tls: true
        rules:
          - DOMAIN,example.com,Primary
          - MATCH,Primary
        """;
        var subscription = new VpnSubscription(Guid.NewGuid(), "clash-routing", yaml, "yaml", DateTimeOffset.UtcNow);

        var result = await _loader.LoadWithRoutingAsync(subscription);
        Assert.Equal(VpnRoutingAction.Proxy, Assert.Single(result.RoutingRules).Action);
    }

}
