using System.Net;
using System.Text.Json.Nodes;
using Assistant.Vpn.KillSwitch;

namespace VpnBroker;

public sealed record PreparedVpnConfig(
    string ConfigJson,
    VpnBootstrapEndpoint BootstrapEndpoint);

/// <summary>
/// Resolves the VPN server before protection is armed and replaces its address with
/// a literal IP. TLS SNI and transport host metadata remain unchanged.
/// </summary>
public static class VpnBootstrapConfigRewriter
{
    public static async Task<PreparedVpnConfig> PrepareAsync(
        string engine,
        string configJson,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolveHost = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(configJson))
            throw new ArgumentException("VPN engine configuration is required.", nameof(configJson));

        var root = JsonNode.Parse(configJson) as JsonObject
            ?? throw new InvalidDataException("VPN engine configuration root must be an object.");
        var outbounds = root["outbounds"] as JsonArray
            ?? throw new InvalidDataException("VPN engine configuration has no outbound list.");
        var proxyOutbounds = outbounds.OfType<JsonObject>()
            .Where(outbound => string.Equals(
                GetString(outbound["tag"]), "proxy", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (proxyOutbounds.Length != 1)
            throw new InvalidDataException("VPN engine configuration must contain exactly one proxy outbound.");

        var proxy = proxyOutbounds[0];
        var normalizedEngine = engine.Trim().ToLowerInvariant();
        string host;
        int port;
        VpnTransportProtocol transport;

        if (normalizedEngine == "xray")
        {
            var protocol = GetString(proxy["protocol"])?.ToLowerInvariant()
                ?? throw new InvalidDataException("Xray proxy protocol is missing.");
            var settings = proxy["settings"] as JsonObject
                ?? throw new InvalidDataException("Xray proxy settings are missing.");
            host = GetString(settings["address"])
                ?? throw new InvalidDataException("Xray proxy server address is missing.");
            port = GetInt32(settings["port"])
                ?? throw new InvalidDataException("Xray proxy server port is missing.");
            transport = protocol switch
            {
                "vless" or "vmess" or "trojan" => VpnTransportProtocol.Tcp,
                "shadowsocks" => VpnTransportProtocol.TcpAndUdp,
                _ => throw new NotSupportedException(
                    $"Kill Switch bootstrap is not configured for Xray protocol '{protocol}'.")
            };
            EnsureXrayServerName(proxy, host);
        }
        else if (normalizedEngine == "sing-box")
        {
            var protocol = GetString(proxy["type"])?.ToLowerInvariant()
                ?? throw new InvalidDataException("sing-box proxy type is missing.");
            host = GetString(proxy["server"])
                ?? throw new InvalidDataException("sing-box proxy server address is missing.");
            port = GetInt32(proxy["server_port"])
                ?? throw new InvalidDataException("sing-box proxy server port is missing.");
            transport = protocol switch
            {
                "hysteria2" or "tuic" => VpnTransportProtocol.Udp,
                _ => throw new NotSupportedException(
                    $"Kill Switch bootstrap is not configured for sing-box protocol '{protocol}'.")
            };
            EnsureSingBoxServerName(proxy, host);
        }
        else
        {
            throw new NotSupportedException("Unsupported VPN engine for Kill Switch bootstrap.");
        }

        if (port is < 1 or > 65535)
            throw new InvalidDataException("VPN proxy server port is outside the valid range.");

        var endpoint = await ResolveLiteralAddressAsync(
            host, transport, port, resolveHost, cancellationToken);

        if (normalizedEngine == "xray")
            ((JsonObject)proxy["settings"]!)["address"] = endpoint.Address.ToString();
        else
            proxy["server"] = endpoint.Address.ToString();

        if (normalizedEngine == "xray")
            DisableXrayDynamicLeakFilters(root);

        return new PreparedVpnConfig(
            root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = false }),
            endpoint);
    }

    private static async Task<VpnBootstrapEndpoint> ResolveLiteralAddressAsync(
        string host,
        VpnTransportProtocol protocol,
        int port,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolver,
        CancellationToken cancellationToken)
    {
        var normalizedHost = host.Trim('[', ']');
        IEnumerable<IPAddress> addresses;
        if (IPAddress.TryParse(normalizedHost, out var literal))
            addresses = [literal];
        else
            addresses = resolver is null
                ? await Dns.GetHostAddressesAsync(normalizedHost, cancellationToken)
                : await resolver(normalizedHost, cancellationToken);

        var valid = addresses.Distinct()
            .Select(address =>
            {
                VpnBootstrapEndpoint.TryCreate(
                    address.ToString(), protocol, port, out var endpoint);
                return endpoint;
            })
            .Where(endpoint => endpoint is not null)
            .Cast<VpnBootstrapEndpoint>()
            .ToArray();

        return valid.FirstOrDefault()
            ?? throw new InvalidOperationException(
                "VPN server hostname did not resolve to a permitted unicast IP address.");
    }

    private static void EnsureXrayServerName(JsonObject proxy, string originalHost)
    {
        if (proxy["streamSettings"] is not JsonObject stream)
            return;

        var security = GetString(stream["security"]);
        if (security?.Equals("tls", StringComparison.OrdinalIgnoreCase) == true)
        {
            var tls = stream["tlsSettings"] as JsonObject
                ?? throw new InvalidDataException("Xray TLS settings are missing.");
            if (string.IsNullOrWhiteSpace(GetString(tls["serverName"])))
                tls["serverName"] = originalHost;
        }
        else if (security?.Equals("reality", StringComparison.OrdinalIgnoreCase) == true)
        {
            var reality = stream["realitySettings"] as JsonObject
                ?? throw new InvalidDataException("Xray REALITY settings are missing.");
            if (string.IsNullOrWhiteSpace(GetString(reality["serverName"])))
                reality["serverName"] = originalHost;
        }
    }

    private static void EnsureSingBoxServerName(JsonObject proxy, string originalHost)
    {
        if (proxy["tls"] is not JsonObject tls || GetBoolean(tls["enabled"]) != true)
            throw new InvalidDataException("sing-box proxy TLS must be enabled for Kill Switch bootstrap.");

        if (string.IsNullOrWhiteSpace(GetString(tls["server_name"])))
            tls["server_name"] = originalHost;
    }

    private static void DisableXrayDynamicLeakFilters(JsonObject root)
    {
        if (root["inbounds"] is not JsonArray inbounds)
            return;
        foreach (var inbound in inbounds.OfType<JsonObject>())
        {
            if (inbound["settings"] is JsonObject settings)
                settings.Remove("autoSystemWfpBlockLeak");
        }
    }

    private static string? GetString(JsonNode? node)
    {
        try { return node?.GetValue<string>(); }
        catch (InvalidOperationException) { return null; }
    }

    private static int? GetInt32(JsonNode? node)
    {
        try { return node?.GetValue<int>(); }
        catch (InvalidOperationException) { return null; }
    }

    private static bool? GetBoolean(JsonNode? node)
    {
        try { return node?.GetValue<bool>(); }
        catch (InvalidOperationException) { return null; }
    }
}
