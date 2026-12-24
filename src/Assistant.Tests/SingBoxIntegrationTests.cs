using System.Diagnostics;
using System.Net;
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
    public void CustomDnsProfileIsAppliedToSingBoxConfig()
    {
        const string link = "hysteria2://secret@example.com:443?sni=example.com";
        using var document = JsonDocument.Parse(
            _builder.BuildTunnelConfig("hysteria2", link, "custom", "192.168.1.1, fd00::53"));
        var servers = document.RootElement.GetProperty("dns").GetProperty("servers")
            .EnumerateArray().ToArray();

        Assert.Equal(new[] { "192.168.1.1", "fd00::53" },
            servers.Select(server => server.GetProperty("server").GetString()).ToArray());
        Assert.All(servers, server => Assert.Equal(53, server.GetProperty("server_port").GetInt32()));
    }

    [Fact]
    public void SystemDnsProfileUsesNumericPublicResolversFromWindowsConfiguration()
    {
        const string link = "hysteria2://secret@example.com:443?sni=example.com";
        var systemDns = new[]
        {
            IPAddress.Parse("9.9.9.9"),
            IPAddress.Parse("2606:4700:4700::1111"),
            IPAddress.Parse("fe80::1"),
            IPAddress.Parse("192.168.1.1"),
            IPAddress.Parse("10.0.0.53"),
            IPAddress.Parse("fd00::1"),
            IPAddress.Parse("224.0.0.1"),
            IPAddress.Any
        };

        using var document = JsonDocument.Parse(
            new SingBoxConfigBuilder().BuildTunnelConfig("hysteria2", link, "system", systemDns));
        var servers = document.RootElement.GetProperty("dns").GetProperty("servers")
            .EnumerateArray().ToArray();

        Assert.Equal(2, servers.Length);
        Assert.Equal("9.9.9.9", servers[0].GetProperty("server").GetString());
        Assert.Equal("2606:4700:4700::1111", servers[1].GetProperty("server").GetString());
        Assert.All(servers, server => Assert.Equal("udp", server.GetProperty("type").GetString()));
        Assert.All(servers, server => Assert.Equal(53, server.GetProperty("server_port").GetInt32()));
        Assert.Equal("dns-remote", document.RootElement.GetProperty("dns").GetProperty("final").GetString());
    }

    [Fact]
    public void SystemDnsProfileRejectsWhenWindowsOnlyHasPrivateResolvers()
    {
        const string link = "hysteria2://secret@example.com:443?sni=example.com";
        var privateDns = new[]
        {
            IPAddress.Parse("192.168.1.1"),
            IPAddress.Parse("10.0.0.53"),
            IPAddress.Parse("fd00::1"),
            IPAddress.Parse("fe80::1")
        };

        var exception = Assert.Throws<InvalidOperationException>(() =>
            new SingBoxConfigBuilder().BuildTunnelConfig("hysteria2", link, "system", privateDns));

        Assert.Contains("DNS", exception.Message);
    }

    [Theory]
    [InlineData("hysteria2", "hysteria2://secret@example.com:443?sni=example.com&obfs=salamander&obfs-password=obfs-secret")]
    [InlineData("tuic", "tuic://d4c3b2a1-1111-2222-3333-0123456789ab:secret@example.com:443?sni=example.com")]
    public async Task GeneratedTunnelConfigPassesPinnedSingBoxValidatorWhenAvailable(
        string protocol, string link)
    {
        var config = _builder.BuildTunnelConfig(
            protocol, link, "cloudflare", systemDnsAddresses: null, customDnsAddresses: null,
            routingEnabled: true, routingProcessNames: "telegram.exe",
            importedRoutingRules: new[]
            {
                VpnRoutingRule.Create(VpnRoutingMatchType.DomainSuffix, "example.com", VpnRoutingAction.Direct),
                VpnRoutingRule.Create(VpnRoutingMatchType.DomainKeyword, "ads", VpnRoutingAction.Block)
            });

        using (var document = JsonDocument.Parse(config))
        {
            var root = document.RootElement;
            var tun = root.GetProperty("inbounds")[0];
            Assert.True(tun.GetProperty("auto_route").GetBoolean());
            Assert.True(tun.GetProperty("strict_route").GetBoolean());
            Assert.Equal("hijack", tun.GetProperty("dns_mode").GetString());
            Assert.Equal("proxy", root.GetProperty("route").GetProperty("final").GetString());
            Assert.Equal("dns-remote", root.GetProperty("route").GetProperty("default_domain_resolver").GetString());
            Assert.True(root.GetProperty("route").GetProperty("auto_detect_interface").GetBoolean());
            var routingRules = root.GetProperty("route").GetProperty("rules").EnumerateArray().ToArray();
            Assert.Equal(3, routingRules.Length);
            Assert.Equal("reject", routingRules[2].GetProperty("action").GetString());
        }

        var executable = Environment.GetEnvironmentVariable("ASSISTANT_SINGBOX_EXE");
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
            return;

        var configPath = Path.Combine(Path.GetTempPath(), $"assistant-singbox-test-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(configPath, config);
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "check", "-c", configPath }
            }) ?? throw new InvalidOperationException("Pinned sing-box validator did not start.");

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            }
            catch (TimeoutException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }

            var output = (await stdout) + Environment.NewLine + (await stderr);
            Assert.True(process.ExitCode == 0,
                $"sing-box rejected the generated TUN configuration (exit {process.ExitCode}): {output}");
        }
        finally
        {
            try { File.Delete(configPath); } catch { }
        }
    }

    [Theory]
    [InlineData("cloudflare", "udp", "1.1.1.1")]
    [InlineData("google", "udp", "8.8.8.8")]
    [InlineData("quad9", "udp", "9.9.9.9")]
    public void PublicDnsProfileIsAppliedToSingBoxConfig(string profile, string expectedType, string expectedServer)
    {
        const string link = "hysteria2://secret@example.com:443?sni=example.com";
        using var document = JsonDocument.Parse(_builder.BuildTunnelConfig("hysteria2", link, profile));
        var dns = document.RootElement.GetProperty("dns").GetProperty("servers")[0];

        Assert.Equal(expectedType, dns.GetProperty("type").GetString());
        if (expectedServer is not null)
            Assert.Equal(expectedServer, dns.GetProperty("server").GetString());
        else
            Assert.False(dns.TryGetProperty("server", out _));
    }

    [Fact]
    public void UnknownDnsProfileIsRejectedBySingBoxBuilder()
    {
        const string link = "hysteria2://secret@example.com:443?sni=example.com";
        Assert.Throws<InvalidOperationException>(() => _builder.BuildTunnelConfig("hysteria2", link, "unknown"));
    }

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
    [InlineData("hysteria2://secret@example.com:443#Fast-server", "HYSTERIA2")]
    [InlineData("hy2://secret@example.com:443#Fast-server", "HY2")]
    [InlineData("tuic://d4c3b2a1-1111-2222-3333-0123456789ab:secret@example.com:443#Fast-server", "TUIC")]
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
        const string payload = "hysteria2://secret@example.com:443#Fast-server";
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "test", encoded, "base64", DateTimeOffset.UtcNow);

        var servers = await _loader.LoadAsync(subscription);

        Assert.Equal("HYSTERIA2", Assert.Single(servers).Protocol);
    }
    [Fact]
    public void ProcessRoutingSendsConfiguredWindowsApplicationsDirectAndKeepsOtherTrafficOnProxy()
    {
        const string link = "hysteria2://secret@example.com:443?sni=example.com";
        var config = _builder.BuildTunnelConfig(
            "hysteria2", link, "cloudflare", systemDnsAddresses: null,
            customDnsAddresses: null, routingEnabled: true,
            routingProcessNames: "telegram.exe;vk.exe");
        using var document = JsonDocument.Parse(config);
        var root = document.RootElement;
        Assert.Equal("proxy", root.GetProperty("route").GetProperty("final").GetString());
        var rule = Assert.Single(root.GetProperty("route").GetProperty("rules").EnumerateArray());
        Assert.Equal(new[] { "telegram.exe", "vk.exe" },
            rule.GetProperty("process_name").EnumerateArray().Select(value => value.GetString()).ToArray());
        Assert.Equal("route", rule.GetProperty("action").GetString());
        Assert.Equal("direct", rule.GetProperty("outbound").GetString());
    }

    [Fact]
    public void ProcessRoutingRejectsUnknownProfile()
    {
        const string link = "hysteria2://secret@example.com:443?sni=example.com";
        Assert.Throws<NotSupportedException>(() => _builder.BuildTunnelConfig(
            "hysteria2", link, "cloudflare", systemDnsAddresses: null,
            customDnsAddresses: null, routingEnabled: true,
            routingProcessNames: "telegram.exe",
            routingRuleProfileId: "unknown-profile"));
    }

    [Fact]
    public void ProcessRoutingRejectsEmptyOrUnsafeProcessNames()
    {
        const string link = "hysteria2://secret@example.com:443?sni=example.com";
        Assert.Throws<InvalidOperationException>(() => _builder.BuildTunnelConfig(
            "hysteria2", link, "cloudflare", systemDnsAddresses: null,
            customDnsAddresses: null, routingEnabled: true, routingProcessNames: ""));
        Assert.Throws<InvalidOperationException>(() => _builder.BuildTunnelConfig(
            "hysteria2", link, "cloudflare", systemDnsAddresses: null,
            customDnsAddresses: null, routingEnabled: true, routingProcessNames: "../app.exe"));
    }
    [Fact]
    public void ImportedRoutingRulesAreMergedWithProcessRoutingAndPreserveActions()
    {
        const string link = "hysteria2://secret@example.com:443?sni=example.com";
        var imported = new[]
        {
            VpnRoutingRule.Create(VpnRoutingMatchType.DomainSuffix, "example.com", VpnRoutingAction.Direct),
            VpnRoutingRule.Create(VpnRoutingMatchType.Domain, "media.example", VpnRoutingAction.Proxy),
            VpnRoutingRule.Create(VpnRoutingMatchType.DomainKeyword, "ads", VpnRoutingAction.Block)
        };

        using var document = JsonDocument.Parse(_builder.BuildTunnelConfig(
            "hysteria2", link, "cloudflare", systemDnsAddresses: null,
            customDnsAddresses: null, routingEnabled: true,
            routingProcessNames: "telegram.exe",
            importedRoutingRules: imported));
        var rules = document.RootElement.GetProperty("route").GetProperty("rules")
            .EnumerateArray().ToArray();

        Assert.Equal(4, rules.Length);
        Assert.Equal("telegram.exe", rules[0].GetProperty("process_name")[0].GetString());
        Assert.Equal("direct", rules[1].GetProperty("outbound").GetString());
        Assert.Equal("proxy", rules[2].GetProperty("outbound").GetString());
        Assert.Equal("reject", rules[3].GetProperty("action").GetString());
        Assert.False(rules[3].TryGetProperty("outbound", out _));
    }

    [Fact]
    public void ImportedRoutingCanRunWithoutProcessRules()
    {
        const string link = "hysteria2://secret@example.com:443?sni=example.com";
        var imported = new[]
        {
            VpnRoutingRule.Create(VpnRoutingMatchType.Domain, "example.com", VpnRoutingAction.Direct)
        };

        using var document = JsonDocument.Parse(_builder.BuildTunnelConfig(
            "hysteria2", link, "cloudflare", systemDnsAddresses: null,
            customDnsAddresses: null, routingEnabled: true,
            routingProcessNames: string.Empty,
            importedRoutingRules: imported));

        Assert.Single(document.RootElement.GetProperty("route").GetProperty("rules").EnumerateArray());
    }

}
