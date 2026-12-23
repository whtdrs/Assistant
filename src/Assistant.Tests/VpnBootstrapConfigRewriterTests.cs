extern alias VpnBrokerAssembly;

using System.Net;
using System.Text.Json.Nodes;
using Assistant.Vpn.KillSwitch;
using VpnBrokerAssembly::VpnBroker;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnBootstrapConfigRewriterTests
{
    [Fact]
    public async Task XrayRewritesServerIpPreservesTlsSniAndDisablesEngineOwnedWfpRules()
    {
        const string config = """
        {
          "inbounds": [{"settings":{"autoSystemWfpBlockLeak":["allexceptlan"]}}],
          "outbounds": [
            {
              "tag":"proxy","protocol":"vless",
              "settings":{"address":"vpn.example.test","port":443},
              "streamSettings":{"security":"tls","tlsSettings":{"serverName":"sni.example.test"}}
            },
            {"tag":"direct","protocol":"freedom"}
          ]
        }
        """;

        var prepared = await VpnBootstrapConfigRewriter.PrepareAsync(
            "xray", config,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("1.1.1.1") }));

        var root = JsonNode.Parse(prepared.ConfigJson)!;
        var proxy = root["outbounds"]![0]!;
        Assert.Equal("1.1.1.1", proxy["settings"]!["address"]!.GetValue<string>());
        Assert.Equal("sni.example.test",
            proxy["streamSettings"]!["tlsSettings"]!["serverName"]!.GetValue<string>());
        Assert.Null(root["inbounds"]![0]!["settings"]!["autoSystemWfpBlockLeak"]);
        Assert.Equal(VpnTransportProtocol.Tcp, prepared.BootstrapEndpoint.Protocol);
    }

    [Fact]
    public async Task XrayShadowsocksUsesTcpAndUdpBootstrapAndPreservesCredentials()
    {
        const string config = """
        {
          "inbounds": [],
          "outbounds": [{
            "tag":"proxy","protocol":"shadowsocks",
            "settings":{"address":"ss.example.test","port":8388,"method":"aes-256-gcm","password":"keep"}
          }]
        }
        """;

        var prepared = await VpnBootstrapConfigRewriter.PrepareAsync(
            "xray", config,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("1.1.1.1") }));

        var proxy = JsonNode.Parse(prepared.ConfigJson)!["outbounds"]![0]!;
        Assert.Equal("1.1.1.1", proxy["settings"]!["address"]!.GetValue<string>());
        Assert.Equal("keep", proxy["settings"]!["password"]!.GetValue<string>());
        Assert.Equal(VpnTransportProtocol.TcpAndUdp, prepared.BootstrapEndpoint.Protocol);
    }

    [Fact]
    public async Task SingBoxRewritesServerIpAndPreservesTlsServerName()
    {
        const string config = """
        {
          "outbounds": [{
            "tag":"proxy","type":"hysteria2","server":"vpn.example.test","server_port":443,
            "tls":{"enabled":true,"server_name":"sni.example.test","insecure":false}
          }]
        }
        """;

        var prepared = await VpnBootstrapConfigRewriter.PrepareAsync(
            "sing-box", config,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("2606:4700:4700::1111") }));

        var proxy = JsonNode.Parse(prepared.ConfigJson)!["outbounds"]![0]!;
        Assert.Equal("2606:4700:4700::1111", proxy["server"]!.GetValue<string>());
        Assert.Equal("sni.example.test", proxy["tls"]!["server_name"]!.GetValue<string>());
        Assert.Equal(VpnTransportProtocol.Udp, prepared.BootstrapEndpoint.Protocol);
    }

    [Fact]
    public async Task RejectsHostnameWithoutUsableLiteralAddress()
    {
        const string config = """
        {
          "outbounds": [{
            "tag":"proxy","protocol":"vless",
            "settings":{"address":"vpn.example.test","port":443}
          }]
        }
        """;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            VpnBootstrapConfigRewriter.PrepareAsync(
                "xray", config,
                (_, _) => Task.FromResult(new[] { IPAddress.Parse("127.0.0.1") })));
    }
}
