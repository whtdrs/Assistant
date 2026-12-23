using System.Text.Json;
using System.Text.Json.Nodes;

namespace Assistant.Services;

/// <summary>
/// Converts the existing core tunnel configuration into a loopback SOCKS endpoint
/// for an external TUN-to-proxy adapter. The server outbound and DNS policy are preserved.
/// </summary>
public static class VpnProxyInboundConfigBuilder
{
    public const string SocksTag = "assistant-socks-in";

    public static string BuildXraySocksConfig(string tunnelConfigJson, int socksPort) =>
        BuildSocksConfig(tunnelConfigJson, socksPort, isSingBox: false);

    public static string BuildSingBoxSocksConfig(string tunnelConfigJson, int socksPort) =>
        BuildSocksConfig(tunnelConfigJson, socksPort, isSingBox: true);

    private static string BuildSocksConfig(string tunnelConfigJson, int socksPort, bool isSingBox)
    {
        if (string.IsNullOrWhiteSpace(tunnelConfigJson))
            throw new InvalidOperationException("VPN core configuration is empty.");
        if (socksPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(socksPort));

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(tunnelConfigJson) as JsonObject;
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("VPN core configuration is not valid JSON.", exception);
        }

        if (root is null)
            throw new InvalidOperationException("VPN core configuration must be a JSON object.");
        var inbounds = root["inbounds"] as JsonArray
            ?? throw new InvalidOperationException("VPN core configuration has no inbound list.");

        inbounds.Clear();
        if (isSingBox)
        {
            inbounds.Add(new JsonObject
            {
                ["type"] = "socks",
                ["tag"] = SocksTag,
                ["listen"] = "127.0.0.1",
                ["listen_port"] = socksPort
            });
        }
        else
        {
            inbounds.Add(new JsonObject
            {
                ["tag"] = SocksTag,
                ["listen"] = "127.0.0.1",
                ["port"] = socksPort,
                ["protocol"] = "socks",
                ["settings"] = new JsonObject
                {
                    ["auth"] = "noauth",
                    ["udp"] = true,
                    ["ip"] = "127.0.0.1"
                }
            });
        }

        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }
}
