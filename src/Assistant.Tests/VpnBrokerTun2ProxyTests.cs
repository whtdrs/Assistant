extern alias VpnBrokerAssembly;
using System.Net;
using System.Text.Json.Nodes;
using BrokerProgram = VpnBrokerAssembly::VpnBroker.Program;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnBrokerTun2ProxyTests
{
    [Fact]
    public void ExtractsXrayServerHostFromValidatedOutboundSettings()
    {
        const string config = """
        {
          "outbounds": [{
            "tag": "proxy",
            "protocol": "vless",
            "settings": { "address": "edge.example.net", "port": 443 }
          }]
        }
        """;

        Assert.Equal("edge.example.net", BrokerProgram.ExtractCoreServerHost(config, "xray"));
    }

    [Fact]
    public void ExtractsSingBoxServerHostFromProxyOutbound()
    {
        const string config = """
        {
          "outbounds": [{
            "type": "hysteria2",
            "tag": "proxy",
            "server": "edge.example.net",
            "server_port": 443
          }]
        }
        """;

        Assert.Equal("edge.example.net", BrokerProgram.ExtractCoreServerHost(config, "sing-box"));
    }

    [Fact]
    public void PinsXrayEndpointWithoutChangingTlsServerName()
    {
        const string config = """
        {
          "outbounds": [{
            "tag": "proxy",
            "protocol": "vless",
            "settings": { "address": "edge.example.net", "port": 443 },
            "streamSettings": {
              "security": "tls",
              "tlsSettings": { "serverName": "edge.example.net" }
            }
          }]
        }
        """;

        var pinned = JsonNode.Parse(BrokerProgram.PinCoreServerHost(
            config, "xray", IPAddress.Parse("203.0.113.15")))!;

        Assert.Equal("203.0.113.15",
            pinned["outbounds"]![0]!["settings"]!["address"]!.GetValue<string>());
        Assert.Equal("edge.example.net",
            pinned["outbounds"]![0]!["streamSettings"]!["tlsSettings"]!["serverName"]!.GetValue<string>());
    }

    [Fact]
    public void PinsSingBoxEndpointWithoutChangingTlsServerName()
    {
        const string config = """
        {
          "outbounds": [{
            "type": "hysteria2",
            "tag": "proxy",
            "server": "edge.example.net",
            "server_port": 443,
            "tls": { "enabled": true, "server_name": "edge.example.net" }
          }]
        }
        """;

        var pinned = JsonNode.Parse(BrokerProgram.PinCoreServerHost(
            config, "sing-box", IPAddress.Parse("203.0.113.16")))!;

        Assert.Equal("203.0.113.16",
            pinned["outbounds"]![0]!["server"]!.GetValue<string>());
        Assert.Equal("edge.example.net",
            pinned["outbounds"]![0]!["tls"]!["server_name"]!.GetValue<string>());
    }
}
