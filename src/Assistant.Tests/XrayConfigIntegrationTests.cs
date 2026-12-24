using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class XrayConfigIntegrationTests
{
    [Theory]
    [InlineData("cloudflare", "1.1.1.1", "1.0.0.1")]
    [InlineData("google", "8.8.8.8", "8.8.4.4")]
    [InlineData("quad9", "9.9.9.9", "149.112.112.112")]
    public void DnsProfileIsAppliedToXrayTun(string profile, string primary, string? secondary)
    {
        const string link = "vless://d4c3b2a1-1111-2222-3333-0123456789ab@example.com:443?encryption=none&security=tls&sni=example.com&type=tcp";
        using var document = JsonDocument.Parse(new XrayConfigBuilder().BuildTunnelConfig("VLESS", link, profile));
        var dns = document.RootElement.GetProperty("inbounds")[0]
            .GetProperty("settings").GetProperty("dns");

        Assert.Equal(primary, dns[0].GetString());
        if (secondary is not null)
            Assert.Equal(secondary, dns[1].GetString());
        else
            Assert.Single(dns.EnumerateArray());
    }

    [Fact]
    public void CustomDnsProfileIsAppliedToXrayTun()
    {
        const string link = "vless://d4c3b2a1-1111-2222-3333-0123456789ab@example.com:443?encryption=none&security=tls&sni=example.com&type=tcp";
        using var document = JsonDocument.Parse(
            new XrayConfigBuilder().BuildTunnelConfig("VLESS", link, "custom", "192.168.1.1, fd00::53"));
        var dns = document.RootElement.GetProperty("inbounds")[0]
            .GetProperty("settings").GetProperty("dns")
            .EnumerateArray().Select(value => value.GetString()).ToArray();

        Assert.Equal(new[] { "192.168.1.1", "fd00::53" }, dns);
    }

    [Fact]
    public void SystemDnsProfileUsesNumericAddressesFromWindowsConfiguration()
    {
        const string link = "vless://d4c3b2a1-1111-2222-3333-0123456789ab@example.com:443?encryption=none&security=tls&sni=example.com&type=tcp";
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

        var config = new XrayConfigBuilder().BuildTunnelConfig("VLESS", link, "system", systemDns);
        using var document = JsonDocument.Parse(config);
        var dns = document.RootElement.GetProperty("inbounds")[0]
            .GetProperty("settings").GetProperty("dns")
            .EnumerateArray().Select(value => value.GetString()).ToArray();

        Assert.Equal(new[] { "9.9.9.9", "2606:4700:4700::1111" }, dns);
        Assert.All(dns, address => Assert.True(IPAddress.TryParse(address, out _)));
    }

    [Fact]
    public void SystemDnsProfileRejectsWhenNoUsableResolverExists()
    {
        const string link = "vless://d4c3b2a1-1111-2222-3333-0123456789ab@example.com:443?encryption=none&security=tls&sni=example.com&type=tcp";
        var unusableDns = new[]
        {
            IPAddress.Any, IPAddress.IPv6Any, IPAddress.Parse("fe80::1"),
            IPAddress.Parse("fd00::1"), IPAddress.Parse("192.168.1.1"),
            IPAddress.Parse("10.0.0.53"), IPAddress.Parse("127.0.0.1"),
            IPAddress.Parse("224.0.0.1")
        };

        var exception = Assert.Throws<InvalidOperationException>(() =>
            new XrayConfigBuilder().BuildTunnelConfig("VLESS", link, "system", unusableDns));

        Assert.Contains("DNS", exception.Message);
    }

    [Fact]
    public void UnknownDnsProfileIsRejectedByXrayBuilder()
    {
        const string link = "vless://d4c3b2a1-1111-2222-3333-0123456789ab@example.com:443?encryption=none&security=tls&sni=example.com&type=tcp";
        Assert.Throws<InvalidOperationException>(() =>
            new XrayConfigBuilder().BuildTunnelConfig("VLESS", link, "unknown"));
    }

    [Theory]
    [InlineData("VLESS", "vless://d4c3b2a1-1111-2222-3333-0123456789ab@example.com:443?encryption=none&security=tls&sni=example.com&type=tcp")]
    [InlineData("VMESS", "vmess://eyJhZGQiOiJleGFtcGxlLmNvbSIsInBvcnQiOiI0NDMiLCJpZCI6ImQ0YzNiMmExLTExMTEtMjIyMi0zMzMzLTAxMjM0NTY3ODlhYiIsImFpZCI6IjAiLCJzY3kiOiJhdXRvIiwibmV0IjoidGNwIiwidGxzIjoidGxzIiwic25pIjoiZXhhbXBsZS5jb20ifQ==")]
    [InlineData("TROJAN", "trojan://test-password@example.com:443?sni=example.com")]
    [InlineData("SS", "ss://YWVzLTI1Ni1nY206cGFzc3dvcmQ=@example.com:8388")]
    public async Task GeneratedTunnelConfigPassesPinnedXrayValidatorWhenAvailable(
        string protocol, string link)
    {
        var config = new XrayConfigBuilder().BuildTunnelConfig(protocol, link);

        using (var document = JsonDocument.Parse(config))
        {
            var tun = document.RootElement.GetProperty("inbounds")[0].GetProperty("settings");
            Assert.Equal("AssistantVPN", tun.GetProperty("name").GetString());
            var gateway = tun.GetProperty("gateway").EnumerateArray()
                .Select(value => value.GetString()).ToArray();
            Assert.Equal(new[] { "172.19.0.1/30", "fdfe:dcba:9876::1/126" }, gateway);
            Assert.Equal(new[] { "allexceptlan" },
                tun.GetProperty("autoSystemWfpBlockLeak").EnumerateArray()
                    .Select(value => value.GetString()).ToArray());
            Assert.Contains("0.0.0.0/0", tun.GetProperty("autoSystemRoutingTable").EnumerateArray()
                .Select(value => value.GetString()));
            Assert.Contains("::/0", tun.GetProperty("autoSystemRoutingTable").EnumerateArray()
                .Select(value => value.GetString()));
        }

        var executable = Environment.GetEnvironmentVariable("ASSISTANT_XRAY_EXE");
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
            return;

        var configPath = Path.Combine(Path.GetTempPath(), $"assistant-xray-test-{Guid.NewGuid():N}.json");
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
                ArgumentList = { "run", "-test", "-c", configPath }
            }) ?? throw new InvalidOperationException("Pinned Xray validator did not start.");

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
                $"Xray rejected the generated TUN configuration (exit {process.ExitCode}): {output}");
        }
        finally
        {
            try { File.Delete(configPath); } catch { }
        }
    }
    [Theory]
    [InlineData("security=tls&security=none&sni=example.com&type=tcp")]
    [InlineData("security=tls&sni=example.com&type=tcp&type=ws")]
    [InlineData("security=tls&sni=example.com&%73ni=attacker.example&type=tcp")]
    public void RejectsDuplicateXrayLinkQueryParameters(string query)
    {
        var link = "vless://d4c3b2a1-1111-2222-3333-0123456789ab@example.com:443?encryption=none&" +
                   query;

        Assert.Throws<InvalidOperationException>(() =>
            new XrayConfigBuilder().BuildTunnelConfig("VLESS", link));
    }

    [Fact]
    public void RejectsDuplicateJsonPropertiesInsideVmessShareLink()
    {
        const string payload = """
        {
          "add": "vmess.example",
          "add": "attacker.example",
          "id": "d4c3b2a1-1111-2222-3333-0123456789ab",
          "port": "443",
          "scy": "auto",
          "net": "tcp",
          "tls": "tls"
        }
        """;
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));

        Assert.Throws<InvalidOperationException>(() =>
            new XrayConfigBuilder().BuildTunnelConfig("VMESS", "vmess://" + encoded));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("4")]
    public void RejectsLegacyVmessAlterId(string alterId)
    {
        var payload = $$"""
        {
          "add": "vmess.example",
          "id": "d4c3b2a1-1111-2222-3333-0123456789ab",
          "port": "443",
          "aid": "{{alterId}}",
          "scy": "auto",
          "net": "tcp",
          "tls": "tls"
        }
        """;
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));

        Assert.Throws<NotSupportedException>(() =>
            new XrayConfigBuilder().BuildTunnelConfig("VMESS", "vmess://" + encoded));
    }

    [Fact]
    public void AcceptsModernVmessWithZeroAlterId()
    {
        const string payload = """
        {
          "add": "vmess.example",
          "id": "d4c3b2a1-1111-2222-3333-0123456789ab",
          "port": "443",
          "aid": "0",
          "scy": "auto",
          "net": "tcp",
          "tls": "tls"
        }
        """;
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));

        using var document = JsonDocument.Parse(
            new XrayConfigBuilder().BuildTunnelConfig("VMESS", "vmess://" + encoded));

        Assert.Equal("vmess", document.RootElement.GetProperty("outbounds")[0]
            .GetProperty("protocol").GetString());
    }

}
