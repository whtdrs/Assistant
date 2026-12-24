using System.Text.Json.Nodes;
using Assistant.Services;

namespace Assistant.Tests;

public sealed class VpnProxyInboundConfigBuilderTests
{
    [Fact]
    public void ReplacesXrayTunInboundWithLoopbackSocksAndPreservesOutbounds()
    {
        const string source = """
        {
          "inbounds": [{ "tag": "assistant-tun", "protocol": "tun" }],
          "outbounds": [{ "tag": "proxy", "protocol": "vless" }]
        }
        """;

        var result = JsonNode.Parse(
            VpnProxyInboundConfigBuilder.BuildXraySocksConfig(source, 23456))!;

        var inbound = result["inbounds"]![0]!;
        Assert.Equal("socks", inbound["protocol"]!.GetValue<string>());
        Assert.Equal("127.0.0.1", inbound["listen"]!.GetValue<string>());
        Assert.Equal(23456, inbound["port"]!.GetValue<int>());
        Assert.Equal(true, inbound["settings"]!["udp"]!.GetValue<bool>());
        Assert.Equal("vless", result["outbounds"]![0]!["protocol"]!.GetValue<string>());
    }

    [Fact]
    public void ReplacesSingBoxTunInboundWithLoopbackSocksAndPreservesRouteAndDns()
    {
        const string source = """
        {
          "inbounds": [{ "type": "tun", "tag": "tun-in" }],
          "outbounds": [{ "type": "hysteria2", "tag": "proxy" }],
          "dns": { "final": "dns-remote" },
          "route": { "final": "proxy" }
        }
        """;

        var result = JsonNode.Parse(
            VpnProxyInboundConfigBuilder.BuildSingBoxSocksConfig(source, 23457))!;

        var inbound = result["inbounds"]![0]!;
        Assert.Equal("socks", inbound["type"]!.GetValue<string>());
        Assert.Equal("127.0.0.1", inbound["listen"]!.GetValue<string>());
        Assert.Equal(23457, inbound["listen_port"]!.GetValue<int>());
        Assert.Equal("dns-remote", result["dns"]!["final"]!.GetValue<string>());
        Assert.Equal("proxy", result["route"]!["final"]!.GetValue<string>());
        Assert.Equal("hysteria2", result["outbounds"]![0]!["type"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public void RejectsInvalidSocksPorts(int port)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VpnProxyInboundConfigBuilder.BuildXraySocksConfig(
                """{"inbounds":[],"outbounds":[]}""", port));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    public void RejectsInvalidCoreConfiguration(string json)
    {
        Assert.Throws<InvalidOperationException>(() =>
            VpnProxyInboundConfigBuilder.BuildXraySocksConfig(json, 23456));
    }

    [Fact]
    public void RejectsEmptyCoreConfiguration()
    {
        Assert.Throws<ArgumentException>(() =>
            VpnProxyInboundConfigBuilder.BuildXraySocksConfig(string.Empty, 23456));
    }
}
