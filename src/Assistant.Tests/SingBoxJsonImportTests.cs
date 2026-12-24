using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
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
    public async Task RejectsUnsupportedSingBoxRouteInsteadOfSilentlyDroppingRules()
    {
        const string json = """
        {
          "outbounds": [
            { "type": "direct", "tag": "direct" },
            { "type": "vless", "tag": "proxy", "server": "vless.example", "server_port": 443,
              "uuid": "d4c3b2a1-1111-2222-3333-0123456789ab" }
          ],
          "route": {
            "final": "proxy",
            "rules": [
              { "action": "route", "domain_suffix": ["example.com"], "outbound": "direct",
                "rule_set": ["geosite-ads"] }
            ]
          }
        }
        """;
        var subscription = new VpnSubscription(Guid.NewGuid(), "singbox-routing", json, "json", DateTimeOffset.UtcNow);

        var exception = await Assert.ThrowsAsync<NotSupportedException>(() => _loader.LoadAsync(subscription));
        Assert.Contains("rule_set", exception.Message, StringComparison.OrdinalIgnoreCase);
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

    [Fact]
    public async Task GeneratedTunnelConfigsPassPinnedSingBoxCoreWhenAvailable()
    {
        var executable = Environment.GetEnvironmentVariable("ASSISTANT_SINGBOX_EXE");
        if (string.IsNullOrWhiteSpace(executable))
            return;

        Assert.True(File.Exists(executable), "Pinned sing-box validator executable was not found.");
        var builder = new SingBoxConfigBuilder();
        var configs = new[]
        {
            builder.BuildTunnelConfig(
                "hysteria2",
                "hysteria2://dummy-password@hy.example:443?sni=hy.example"),
            builder.BuildTunnelConfig(
                "tuic",
                "tuic://d4c3b2a1-1111-2222-3333-0123456789ab:dummy-password@tuic.example:443?sni=tuic.example")
        };

        foreach (var config in configs)
        {
            var path = Path.Combine(Path.GetTempPath(), $"assistant-singbox-check-{Guid.NewGuid():N}.json");
            try
            {
                await File.WriteAllTextAsync(path, config);
                using var process = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = executable,
                        WorkingDirectory = Path.GetDirectoryName(executable)!,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    }
                };
                process.StartInfo.ArgumentList.Add("check");
                process.StartInfo.ArgumentList.Add("-c");
                process.StartInfo.ArgumentList.Add(path);

                Assert.True(process.Start(), "Could not start pinned sing-box validator.");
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
                    $"Pinned sing-box rejected generated tunnel config: {output}");
            }
            finally
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task ImportedSingBoxOutboundsBuildValidEngineConfigurations()
    {
        const string json = """
        {
          "outbounds": [
            { "type": "vless", "server": "vless.example", "server_port": 443,
              "uuid": "d4c3b2a1-1111-2222-3333-0123456789ab",
              "tls": { "enabled": true } },
            { "type": "vmess", "server": "vmess.example", "server_port": 443,
              "uuid": "d4c3b2a1-1111-2222-3333-0123456789ab" },
            { "type": "trojan", "server": "trojan.example", "server_port": 443,
              "password": "dummy-password", "tls": { "enabled": true } },
            { "type": "shadowsocks", "server": "ss.example", "server_port": 8388,
              "method": "aes-256-gcm", "password": "dummy-password" },
            { "type": "hysteria2", "server": "hy.example", "server_port": 443,
              "password": "dummy-password", "tls": { "enabled": true } },
            { "type": "tuic", "server": "tuic.example", "server_port": 443,
              "uuid": "d4c3b2a1-1111-2222-3333-0123456789ab",
              "password": "dummy-password", "tls": { "enabled": true } }
          ]
        }
        """;
        var subscription = new VpnSubscription(Guid.NewGuid(), "json", json, "json", DateTimeOffset.UtcNow);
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
    public async Task SingBoxHysteriaObfuscationAndTlsFieldsSurviveConversion()
    {
        const string json = """
        {
          "outbounds": [
            {
              "type": "hysteria2",
              "tag": "Hy2 edge",
              "server": "hy.example",
              "server_port": 443,
              "password": "dummy-password",
              "tls": {
                "enabled": true,
                "server_name": "tls.example",
                "alpn": ["h3"]
              },
              "obfs": {
                "type": "salamander",
                "password": "dummy-obfs"
              }
            }
          ]
        }
        """;
        var subscription = new VpnSubscription(Guid.NewGuid(), "json", json, "json", DateTimeOffset.UtcNow);
        var server = Assert.Single(await _loader.LoadAsync(subscription));
        using var document = System.Text.Json.JsonDocument.Parse(
            new SingBoxConfigBuilder().BuildTunnelConfig(server.Protocol, server.Address));
        var outbound = document.RootElement.GetProperty("outbounds")[0];
        Assert.Equal("dummy-obfs", outbound.GetProperty("obfs").GetProperty("password").GetString());
        var tls = outbound.GetProperty("tls");
        Assert.Equal("tls.example", tls.GetProperty("server_name").GetString());
        Assert.Equal("h3", tls.GetProperty("alpn")[0].GetString());
        Assert.False(tls.GetProperty("insecure").GetBoolean());
    }
}
