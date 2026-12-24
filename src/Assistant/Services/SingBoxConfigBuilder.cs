using System.Text.Json;
using System.Text.Json.Nodes;

namespace Assistant.Services;

/// <summary>
/// Builds a constrained sing-box TUN configuration from supported share links.
/// User-supplied arbitrary JSON is deliberately not executed by the privileged broker.
/// </summary>
public sealed class SingBoxConfigBuilder
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    public string BuildTunnelConfig(
        string protocol,
        string address,
        string dnsProfile = "cloudflare",
        string? customDnsAddresses = null) =>
        BuildTunnelConfig(protocol, address, dnsProfile,
            systemDnsAddresses: null, customDnsAddresses: customDnsAddresses);

    internal string BuildTunnelConfig(
        string protocol,
        string address,
        string dnsProfile,
        IReadOnlyList<System.Net.IPAddress>? systemDnsAddresses,
        string? customDnsAddresses = null,
        bool routingEnabled = false,
        string? routingProcessNames = null,
        string? routingRuleProfileId = "ru-apps-direct",
        IReadOnlyList<VpnRoutingRule>? importedRoutingRules = null)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri))
            throw new InvalidOperationException("Некорректная VPN-ссылка.");

        var normalizedProtocol = protocol.Trim().ToLowerInvariant();
        if (!uri.Scheme.Equals(normalizedProtocol, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Протокол сервера не совпадает со ссылкой.");

        var dnsAddresses = VpnDnsResolver.ResolveDnsAddresses(
            dnsProfile, systemDnsAddresses, customDnsAddresses);
        var dnsServers = new JsonArray();
        for (var index = 0; index < dnsAddresses.Length; index++)
        {
            dnsServers.Add(new JsonObject
            {
                ["type"] = "udp",
                ["tag"] = index == 0 ? "dns-remote" : $"dns-remote-{index}",
                ["server"] = dnsAddresses[index],
                ["server_port"] = 53
            });
        }
        var outbound = normalizedProtocol switch
        {
            "hysteria2" or "hy2" => BuildHysteria2(uri),
            "tuic" => BuildTuic(uri),
            _ => throw new NotSupportedException(
                "Этот протокол пока не подключён к sing-box. Поддерживаются Hysteria2 и TUIC.")
        };

        var route = new JsonObject
        {
            ["default_domain_resolver"] = "dns-remote",
            ["auto_detect_interface"] = true,
            ["final"] = "proxy"
        };

        if (routingEnabled)
        {
            if (!string.Equals(routingRuleProfileId, "ru-apps-direct", StringComparison.Ordinal))
                throw new NotSupportedException("Выбранный профиль маршрутизации не поддерживается этой версией Assistant.");

            var rules = new JsonArray();
            var processNames = (routingProcessNames ?? string.Empty)
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(name =>
                {
                    try
                    {
                        return VpnRoutingRule.Create(
                            VpnRoutingMatchType.ProcessName, name, VpnRoutingAction.Direct).Value;
                    }
                    catch (ArgumentException exception)
                    {
                        throw new InvalidOperationException(
                            "Список процессов маршрутизации содержит недопустимое имя.", exception);
                    }
                })
                .ToArray();

            if (processNames.Length > 128)
                throw new InvalidOperationException("Список процессов маршрутизации не может превышать 128 процессов.");
            if (processNames.Length > 0)
            {
                rules.Add(new JsonObject
                {
                    ["process_name"] = new JsonArray(processNames.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()),
                    ["action"] = "route",
                    ["outbound"] = "direct"
                });
            }

            var imported = importedRoutingRules ?? Array.Empty<VpnRoutingRule>();
            if (imported.Count > 512)
                throw new InvalidOperationException("Количество импортированных правил маршрутизации превышает лимит 512.");

            foreach (var sourceRule in imported)
            {
                if (sourceRule is null)
                    throw new InvalidOperationException("Импортированное правило маршрутизации не может быть пустым.");

                VpnRoutingRule rule;
                try
                {
                    rule = VpnRoutingRule.Create(sourceRule.MatchType, sourceRule.Value, sourceRule.Action);
                }
                catch (ArgumentException exception)
                {
                    throw new InvalidOperationException("Импортированное правило маршрутизации содержит недопустимое значение.", exception);
                }

                var matchName = rule.MatchType switch
                {
                    VpnRoutingMatchType.Domain => "domain",
                    VpnRoutingMatchType.DomainSuffix => "domain_suffix",
                    VpnRoutingMatchType.DomainKeyword => "domain_keyword",
                    VpnRoutingMatchType.IpCidr => "ip_cidr",
                    VpnRoutingMatchType.ProcessName => "process_name",
                    _ => throw new NotSupportedException("Тип условия импортированного правила не поддерживается.")
                };

                var jsonRule = new JsonObject
                {
                    [matchName] = new JsonArray(rule.Value),
                    ["action"] = rule.Action == VpnRoutingAction.Block ? "reject" : "route"
                };
                if (rule.Action != VpnRoutingAction.Block)
                    jsonRule["outbound"] = rule.Action == VpnRoutingAction.Direct ? "direct" : "proxy";
                rules.Add(jsonRule);
            }

            if (rules.Count == 0)
                throw new InvalidOperationException("Для маршрутизации не задано ни одного правила.");
            route["rules"] = rules;
        }

        var root = new JsonObject
        {
            ["log"] = new JsonObject { ["level"] = "warn" },
            ["dns"] = new JsonObject
            {
                ["servers"] = dnsServers,
                ["final"] = "dns-remote"
            },
            ["inbounds"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "tun",
                    ["tag"] = "tun-in",
                    ["interface_name"] = "AssistantVPN",
                    ["address"] = new JsonArray("172.19.0.1/30", "fdfe:dcba:9876::1/126"),
                    ["mtu"] = 1400,
                    ["dns_mode"] = "hijack",
                    ["auto_route"] = true,
                    ["strict_route"] = true,
                    ["stack"] = "system"
                }
            },
            ["outbounds"] = new JsonArray
            {
                outbound,
                new JsonObject { ["type"] = "direct", ["tag"] = "direct" }
            },
            ["route"] = route
        };

        return root.ToJsonString(JsonOptions);
    }

    private static JsonObject BuildHysteria2(Uri uri)
    {
        var (host, port) = RequireEndpoint(uri);
        var password = Uri.UnescapeDataString(uri.UserInfo);
        if (string.IsNullOrWhiteSpace(password))
            throw new InvalidOperationException("В Hysteria2-ссылке отсутствует пароль.");

        var query = ParseQuery(uri.Query);
        EnsureSupportedQueryParameters(query, "sni", "alpn", "obfs", "obfs-password");
        var tls = BuildTls(host, query);
        var outbound = new JsonObject
        {
            ["type"] = "hysteria2",
            ["tag"] = "proxy",
            ["server"] = host,
            ["server_port"] = port,
            ["password"] = password,
            ["tls"] = tls
        };

        if (!query.ContainsKey("obfs") && query.ContainsKey("obfs-password"))
            throw new InvalidOperationException("Для obfs-password необходимо указать obfs.");

        if (query.TryGetValue("obfs", out var obfsType) &&
            !string.IsNullOrWhiteSpace(obfsType))
        {
            if (!obfsType.Equals("salamander", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("Для Hysteria2 сейчас поддерживается obfs salamander.");

            if (!query.TryGetValue("obfs-password", out var obfsPassword) ||
                string.IsNullOrWhiteSpace(obfsPassword))
                throw new InvalidOperationException("Для obfs salamander нужен obfs-password.");

            outbound["obfs"] = new JsonObject
            {
                ["type"] = "salamander",
                ["password"] = obfsPassword
            };
        }

        return outbound;
    }

    private static JsonObject BuildTuic(Uri uri)
    {
        var (host, port) = RequireEndpoint(uri);
        var credentials = Uri.UnescapeDataString(uri.UserInfo).Split(':', 2);
        if (credentials.Length != 2 ||
            !Guid.TryParse(credentials[0], out var uuid) ||
            string.IsNullOrWhiteSpace(credentials[1]))
            throw new InvalidOperationException("TUIC требует корректные UUID и пароль.");

        var query = ParseQuery(uri.Query);
        EnsureSupportedQueryParameters(query, "sni", "alpn", "congestion_control", "udp_relay_mode");
        var outbound = new JsonObject
        {
            ["type"] = "tuic",
            ["tag"] = "proxy",
            ["server"] = host,
            ["server_port"] = port,
            ["uuid"] = uuid.ToString("D"),
            ["password"] = credentials[1],
            ["congestion_control"] = GetAllowed(query, "congestion_control",
                new[] { "cubic", "new_reno", "bbr" }, "cubic"),
            ["udp_relay_mode"] = GetAllowed(query, "udp_relay_mode",
                new[] { "native", "quic" }, "native"),
            ["zero_rtt_handshake"] = false,
            ["tls"] = BuildTls(host, query)
        };

        return outbound;
    }

    private static JsonObject BuildTls(string host, IReadOnlyDictionary<string, string> query)
    {
        var serverName = query.TryGetValue("sni", out var sni) && !string.IsNullOrWhiteSpace(sni)
            ? sni
            : host;

        if (serverName.Length > 253 ||
            serverName.Any(char.IsWhiteSpace) ||
            serverName.Any(char.IsControl) ||
            serverName.Contains('/') ||
            serverName.Contains('@') ||
            (!System.Net.IPAddress.TryParse(serverName, out _) &&
             Uri.CheckHostName(serverName) != UriHostNameType.Dns))
            throw new InvalidOperationException("Некорректное имя TLS-сервера.");

        var tls = new JsonObject
        {
            ["enabled"] = true,
            ["server_name"] = serverName,
            ["insecure"] = false
        };

        if (query.TryGetValue("alpn", out var alpn) && !string.IsNullOrWhiteSpace(alpn))
            tls["alpn"] = new JsonArray(alpn.Split(',',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());

        return tls;
    }

    private static (string Host, int Port) RequireEndpoint(Uri uri)
    {
        var host = uri.DnsSafeHost.Trim('[', ']');
        if (string.IsNullOrWhiteSpace(host) || uri.Port is < 1 or > 65535)
            throw new InvalidOperationException("В VPN-ссылке отсутствует корректный сервер или порт.");

        return (host, uri.Port);
    }

    private static string GetAllowed(
        IReadOnlyDictionary<string, string> query,
        string key,
        IReadOnlyCollection<string> allowed,
        string fallback)
    {
        if (!query.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
            return fallback;

        return allowed.Contains(value, StringComparer.OrdinalIgnoreCase)
            ? value.ToLowerInvariant()
            : throw new InvalidOperationException($"Недопустимое значение параметра {key}.");
    }

    private static void EnsureSupportedQueryParameters(
        IReadOnlyDictionary<string, string> query,
        params string[] allowed)
    {
        var supported = new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);
        var unsupported = query.Keys.FirstOrDefault(key => !supported.Contains(key));
        if (unsupported is not null)
            throw new NotSupportedException($"Параметр VPN-ссылки «{unsupported}» пока не поддерживается.");
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = item.IndexOf('=');
            var key = Uri.UnescapeDataString((separator < 0 ? item : item[..separator]).Replace('+', ' '));
            var value = Uri.UnescapeDataString((separator < 0 ? string.Empty : item[(separator + 1)..]).Replace('+', ' '));
            if (string.IsNullOrWhiteSpace(key) || !result.TryAdd(key, value))
                throw new InvalidOperationException("VPN-ссылка содержит пустой или повторяющийся параметр.");
        }

        return result;
    }
}
