using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Assistant.Services;

public sealed class XrayConfigBuilder
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    public string BuildTunnelConfig(VpnServer server) =>
        BuildTunnelConfig(server.Protocol, server.Address);

    public string BuildTunnelConfig(string serverProtocol, string serverAddress, string dnsProfile = "cloudflare") =>
        BuildTunnelConfig(serverProtocol, serverAddress, dnsProfile, systemDnsAddresses: null);

    internal string BuildTunnelConfig(
        string serverProtocol,
        string serverAddress,
        string dnsProfile,
        IReadOnlyList<IPAddress>? systemDnsAddresses)
    {
        var dnsAddresses = ResolveDnsAddresses(dnsProfile, systemDnsAddresses);
        var protocol = serverProtocol.ToUpperInvariant();
        var outbound = protocol switch
        {
            "VLESS" => BuildVless(serverAddress),
            "VMESS" => BuildVmess(serverAddress),
            "TROJAN" => BuildTrojan(serverAddress),
            "SS" or "SHADOWSOCKS" => BuildShadowsocks(serverAddress),
            _ => throw new InvalidOperationException("Выбранный протокол пока не поддерживается VPN-движком.")
        };

        var config = new JsonObject
        {
            ["log"] = new JsonObject { ["loglevel"] = "warning" },
            ["inbounds"] = new JsonArray
            {
                new JsonObject
                {
                    ["tag"] = "assistant-tun",
                    ["protocol"] = "tun",
                    ["settings"] = new JsonObject
                    {
                        ["name"] = "AssistantVPN",
                        ["desc"] = "Assistant VPN",
                        ["mtu"] = 1500,
                        ["gateway"] = new JsonArray("172.19.0.1/30", "fdfe:dcba:9876::1/126"),
                        ["dns"] = new JsonArray(dnsAddresses.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
                        ["autoSystemRoutingTable"] = new JsonArray(JsonValue.Create("0.0.0.0/0"), JsonValue.Create("::/0")),
                        ["autoOutboundsInterface"] = "auto",
                        ["autoSystemWfpBlockLeak"] = new JsonArray(JsonValue.Create("dns"), JsonValue.Create("misconfigtun"))
                    }
                }
            },
            ["outbounds"] = new JsonArray(
                outbound,
                new JsonObject
                {
                    ["tag"] = "direct",
                    ["protocol"] = "freedom"
                })
        };

        return config.ToJsonString(JsonOptions);
    }

    private static string[] ResolveDnsAddresses(
        string profile,
        IReadOnlyList<IPAddress>? systemDnsAddresses) => profile switch
    {
        "system" => ResolveSystemDnsAddresses(systemDnsAddresses ?? GetWindowsSystemDnsAddresses()),
        "cloudflare" => new[] { "1.1.1.1", "1.0.0.1" },
        "google" => new[] { "8.8.8.8", "8.8.4.4" },
        "quad9" => new[] { "9.9.9.9", "149.112.112.112" },
        _ => throw new InvalidOperationException("Неизвестный DNS-профиль VPN.")
    };

    internal static string[] ResolveSystemDnsAddresses(IEnumerable<IPAddress> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);

        var resolved = addresses
            .Where(IsUsableSystemDnsAddress)
            .Select(address => address.AddressFamily == AddressFamily.InterNetworkV6
                ? new IPAddress(address.GetAddressBytes())
                : address)
            .Distinct()
            .Take(8)
            .Select(address => address.ToString())
            .ToArray();

        if (resolved.Length == 0)
            throw new InvalidOperationException(
                "Windows не сообщил подходящие системные DNS-серверы. Выберите Cloudflare, Google или Quad9.");

        return resolved;
    }

    private static bool IsUsableSystemDnsAddress(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            var first = bytes[0];
            var second = bytes[1];

            // A DNS server in a private LAN (commonly the Wi-Fi router) cannot
            // be assumed reachable through a remote VPN exit. Sending its queries
            // into the tunnel would leave the adapter configured but DNS unusable.
            return first is not (0 or 10 or 127) &&
                   !(first == 100 && second is >= 64 and <= 127) &&
                   !(first == 169 && second == 254) &&
                   !(first == 172 && second is >= 16 and <= 31) &&
                   !(first == 192 && second == 0) &&
                   !(first == 192 && second == 0 && bytes[2] == 2) &&
                   !(first == 192 && second == 168) &&
                   !(first == 198 && second is 18 or 19) &&
                   !(first == 198 && second == 51 && bytes[2] == 100) &&
                   !(first == 203 && second == 0 && bytes[2] == 113) &&
                   first < 224;
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            return false;

        var ipv6 = address.GetAddressBytes();
        // Only global-unicast IPv6 (2000::/3) is suitable as a remote resolver.
        // Exclude the documentation prefix, which is not globally routable.
        return (ipv6[0] & 0xE0) == 0x20 &&
               !(ipv6[0] == 0x20 && ipv6[1] == 0x01 &&
                 ipv6[2] == 0x0D && ipv6[3] == 0xB8);
    }

    private static IReadOnlyList<IPAddress> GetWindowsSystemDnsAddresses()
    {
        var addresses = new List<IPAddress>();
        try
        {
            foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (network.OperationalStatus != OperationalStatus.Up ||
                    network.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    network.Name.Contains("AssistantVPN", StringComparison.OrdinalIgnoreCase) ||
                    network.Description.Contains("Assistant VPN", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    var properties = network.GetIPProperties();
                    var hasGateway = properties.GatewayAddresses.Any(gateway =>
                        gateway.Address.AddressFamily switch
                        {
                            AddressFamily.InterNetwork => !gateway.Address.Equals(IPAddress.Any),
                            AddressFamily.InterNetworkV6 => !gateway.Address.Equals(IPAddress.IPv6Any),
                            _ => false
                        });

                    if (hasGateway)
                        addresses.AddRange(properties.DnsAddresses);
                }
                catch (NetworkInformationException)
                {
                    // Ignore a transiently unavailable adapter and inspect the others.
                }
            }
        }
        catch (NetworkInformationException exception)
        {
            throw new InvalidOperationException(
                "Не удалось получить системные DNS-настройки Windows.", exception);
        }

        return addresses;
    }

    private static JsonObject BuildVless(string link)
    {
        var uri = ParseUri(link, "vless");
        var userId = Uri.UnescapeDataString(uri.UserInfo);
        if (!Guid.TryParse(userId, out _))
            throw new InvalidOperationException("В VLESS-ссылке указан неверный идентификатор пользователя.");

        var host = RequiredHost(uri);
        var security = Query(uri, "security") ?? "none";
        var encryption = Query(uri, "encryption") ?? "none";
        if (!encryption.Equals("none", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Расширенные VLESS Encryption-профили пока не поддерживаются.");

        if (security.Equals("none", StringComparison.OrdinalIgnoreCase) &&
            !IsPrivateHost(host))
            throw new InvalidOperationException(
                "Публичный VLESS-сервер без TLS или REALITY отклонён: соединение было бы незащищённым.");

        var flow = Query(uri, "flow");
        if (!string.IsNullOrWhiteSpace(flow) &&
            (!flow.Equals("xtls-rprx-vision", StringComparison.OrdinalIgnoreCase) ||
             (!security.Equals("tls", StringComparison.OrdinalIgnoreCase) &&
              !security.Equals("reality", StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException("Поддерживается только VLESS Vision с TLS или REALITY.");

        var settings = new JsonObject
        {
            ["address"] = host,
            ["port"] = RequiredPort(uri),
            ["id"] = userId,
            ["encryption"] = encryption
        };

        if (!string.IsNullOrWhiteSpace(flow))
            settings["flow"] = flow;

        if (security.Equals("reality", StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(Query(uri, "sni")) ||
             string.IsNullOrWhiteSpace(Query(uri, "fp")) ||
             string.IsNullOrWhiteSpace(Query(uri, "pbk"))))
            throw new InvalidOperationException("Для VLESS REALITY нужны параметры SNI, fingerprint и public key.");

        return CreateOutbound("vless", settings, BuildStreamSettings(uri));
    }

    private static JsonObject BuildTrojan(string link)
    {
        var uri = ParseUri(link, "trojan");
        var password = Uri.UnescapeDataString(uri.UserInfo);
        if (string.IsNullOrWhiteSpace(password))
            throw new InvalidOperationException("В Trojan-ссылке отсутствует пароль.");

        var host = RequiredHost(uri);
        var security = Query(uri, "security") ?? "tls";
        if (!security.Equals("tls", StringComparison.OrdinalIgnoreCase) &&
            !security.Equals("none", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Для Trojan поддерживаются только TLS и доверенные приватные подключения.");

        if (security.Equals("none", StringComparison.OrdinalIgnoreCase) && !IsPrivateHost(host))
            throw new InvalidOperationException(
                "Публичный Trojan-сервер без TLS отклонён: соединение было бы незащищённым.");

        var settings = new JsonObject
        {
            ["address"] = host,
            ["port"] = RequiredPort(uri),
            ["password"] = password
        };

        return CreateOutbound("trojan", settings, BuildStreamSettings(uri, "tls"));
    }

    private static JsonObject BuildVmess(string link)
    {
        var payload = link["vmess://".Length..].Split('#', 2)[0];
        var json = DecodeBase64(payload);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        var address = NormalizeHost(
            JsonString(root, "add") ?? JsonString(root, "address") ?? string.Empty);
        var id = JsonString(root, "id") ?? string.Empty;
        var portText = JsonString(root, "port") ?? string.Empty;
        if (!IsValidServerName(address) ||
            string.IsNullOrWhiteSpace(id) ||
            (Encoding.UTF8.GetByteCount(id) >= 30 && !Guid.TryParse(id, out _)) ||
            !int.TryParse(portText, out var port) || port is < 1 or > 65535)
            throw new InvalidOperationException("VMess-ссылка содержит неверные параметры сервера.");

        var vmessSecurity = JsonString(root, "scy") is { Length: > 0 } security
            ? security.ToLowerInvariant()
            : "auto";
        if (vmessSecurity is not ("auto" or "none" or "zero" or "aes-128-gcm" or "chacha20-poly1305"))
            throw new NotSupportedException("Этот режим шифрования VMess пока не поддерживается.");

        var transport = JsonString(root, "net") ?? "tcp";
        var tls = JsonString(root, "tls") ?? "none";
        if (!tls.Equals("tls", StringComparison.OrdinalIgnoreCase) &&
            !tls.Equals("none", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("VMess содержит неизвестный TLS-режим.");

        if (tls.Equals("none", StringComparison.OrdinalIgnoreCase) &&
            (vmessSecurity is "none" or "zero") && !IsPrivateHost(address))
            throw new InvalidOperationException("Публичный VMess-сервер без шифрования отклонён.");

        var settings = new JsonObject
        {
            ["address"] = address,
            ["port"] = port,
            ["id"] = id,
            ["security"] = vmessSecurity
        };

        var serverName = JsonString(root, "sni");
        if (string.IsNullOrWhiteSpace(serverName))
            serverName = address;
        var stream = BuildStreamSettings(
            transport, tls.Equals("tls", StringComparison.OrdinalIgnoreCase) ? "tls" : "none",
            serverName, JsonString(root, "fp"),
            JsonString(root, "host"), JsonString(root, "path"),
            null, null, null, JsonString(root, "alpn"));

        return CreateOutbound("vmess", settings, stream);
    }

    private static JsonObject BuildShadowsocks(string link)
    {
        var raw = link["ss://".Length..].Split('#', 2)[0];
        Uri? uri = null;

        if (Uri.TryCreate("ss://" + raw, UriKind.Absolute, out var modern) &&
            !string.IsNullOrWhiteSpace(modern.Host) &&
            !string.IsNullOrWhiteSpace(modern.UserInfo))
        {
            uri = modern;
        }
        else
        {
            var decoded = DecodeBase64(raw);
            if (Uri.TryCreate("ss://" + decoded, UriKind.Absolute, out var legacy))
                uri = legacy;
        }

        if (uri is null || string.IsNullOrWhiteSpace(uri.DnsSafeHost))
            throw new InvalidOperationException("Не удалось разобрать Shadowsocks-ссылку.");

        var credentials = Uri.UnescapeDataString(uri.UserInfo);
        if (!credentials.Contains(':'))
            credentials = DecodeBase64(credentials);
        if (Query(uri, "plugin") is not null)
            throw new InvalidOperationException("Shadowsocks plugin-параметры пока не поддерживаются.");
        var separator = credentials.IndexOf(':');
        if (separator <= 0 || separator == credentials.Length - 1)
            throw new InvalidOperationException("Shadowsocks-ссылка не содержит метод шифрования и пароль.");

        var method = credentials[..separator].ToLowerInvariant();
        var supportedMethods = new HashSet<string>(StringComparer.Ordinal)
        {
            "aes-128-gcm", "aes-256-gcm", "chacha20-ietf-poly1305",
            "chacha20-poly1305", "xchacha20-ietf-poly1305", "xchacha20-poly1305",
            "2022-blake3-aes-128-gcm",
            "2022-blake3-aes-256-gcm", "2022-blake3-chacha20-poly1305"
        };
        if (!supportedMethods.Contains(method))
            throw new NotSupportedException("Этот метод шифрования Shadowsocks пока не поддерживается.");

        var settings = new JsonObject
        {
            ["address"] = NormalizeHost(uri.DnsSafeHost),
            ["port"] = RequiredPort(uri),
            ["method"] = method,
            ["password"] = credentials[(separator + 1)..]
        };

        return CreateOutbound("shadowsocks", settings, null);
    }

    private static JsonObject CreateOutbound(
        string protocol,
        JsonObject settings,
        JsonObject? streamSettings)
    {
        var outbound = new JsonObject
        {
            ["tag"] = "proxy",
            ["protocol"] = protocol,
            ["settings"] = settings
        };

        if (streamSettings is not null)
            outbound["streamSettings"] = streamSettings;

        return outbound;
    }

    private static JsonObject BuildStreamSettings(Uri uri, string defaultSecurity = "none")
    {
        var security = Query(uri, "security") ?? defaultSecurity;
        var serverName = Query(uri, "sni");
        if (security.Equals("tls", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(serverName))
            serverName = uri.DnsSafeHost;

        return BuildStreamSettings(
            Query(uri, "type") ?? "tcp",
            security,
            serverName,
            Query(uri, "fp"),
            Query(uri, "host"),
            Query(uri, "path"),
            Query(uri, "serviceName"),
            Query(uri, "authority"),
            Query(uri, "pbk"),
            Query(uri, "alpn"),
            Query(uri, "sid"),
            Query(uri, "spx"),
            Query(uri, "mode"));
    }

    private static JsonObject BuildStreamSettings(
        string transport,
        string security,
        string? serverName,
        string? fingerprint,
        string? host,
        string? path,
        string? serviceName,
        string? authority,
        string? publicKey,
        string? alpn,
        string? shortId = null,
        string? spiderX = null,
        string? mode = null)
    {
        var method = transport.ToLowerInvariant() switch
        {
            "tcp" or "raw" => "raw",
            "ws" or "websocket" => "websocket",
            "grpc" => "grpc",
            "xhttp" or "splithttp" => "xhttp",
            "httpupgrade" => "httpupgrade",
            _ => throw new InvalidOperationException("Этот транспорт пока не поддерживается в Xray-конфигурации.")
        };

        var stream = new JsonObject
        {
            ["method"] = method,
            ["security"] = security.ToLowerInvariant()
        };

        if (method == "websocket")
        {
            var ws = new JsonObject { ["path"] = path ?? "/" };
            if (!string.IsNullOrWhiteSpace(host))
                ws["headers"] = new JsonObject { ["Host"] = host };
            stream["wsSettings"] = ws;
        }
        else if (method == "grpc")
        {
            stream["grpcSettings"] = new JsonObject
            {
                ["serviceName"] = serviceName ?? path?.Trim('/') ?? string.Empty,
                ["authority"] = authority ?? host ?? string.Empty
            };
        }
        else if (method == "xhttp")
        {
            var xhttp = new JsonObject { ["path"] = path ?? "/" };
            if (!string.IsNullOrWhiteSpace(host))
                xhttp["host"] = host;
            if (!string.IsNullOrWhiteSpace(mode))
                xhttp["mode"] = mode;
            stream["xhttpSettings"] = xhttp;
        }
        else if (method == "httpupgrade")
        {
            var upgrade = new JsonObject { ["path"] = path ?? "/" };
            if (!string.IsNullOrWhiteSpace(host))
                upgrade["host"] = host;
            stream["httpupgradeSettings"] = upgrade;
        }

        if (security.Equals("tls", StringComparison.OrdinalIgnoreCase))
        {
            var tls = new JsonObject();
            if (!string.IsNullOrWhiteSpace(serverName))
            {
                if (!IsValidServerName(serverName))
                    throw new InvalidOperationException("Указан неверный TLS SNI.");
                tls["serverName"] = serverName;
            }
            if (!string.IsNullOrWhiteSpace(fingerprint))
            {
                if (!IsSupportedFingerprint(fingerprint))
                    throw new InvalidOperationException("Указан неподдерживаемый TLS fingerprint.");
                tls["fingerprint"] = fingerprint;
            }
            if (!string.IsNullOrWhiteSpace(alpn))
                tls["alpn"] = new JsonArray(alpn.Split(',',
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
            stream["tlsSettings"] = tls;
        }
        else if (security.Equals("reality", StringComparison.OrdinalIgnoreCase))
        {
            if (method is not ("raw" or "xhttp" or "grpc"))
                throw new InvalidOperationException("REALITY совместим только с RAW, XHTTP и gRPC.");
            if (string.IsNullOrWhiteSpace(serverName) ||
                string.IsNullOrWhiteSpace(fingerprint) ||
                string.IsNullOrWhiteSpace(publicKey))
                throw new InvalidOperationException("В REALITY-ссылке отсутствуют обязательные параметры.");

            if (!IsValidServerName(serverName))
                throw new InvalidOperationException("В REALITY указан неверный SNI.");
            if (!IsSupportedFingerprint(fingerprint))
                throw new InvalidOperationException("В REALITY указан неподдерживаемый fingerprint.");
            if (!IsValidRealityPublicKey(publicKey))
                throw new InvalidOperationException("В REALITY указан неверный public key.");
            if (!string.IsNullOrWhiteSpace(shortId) && !IsValidShortId(shortId))
                throw new InvalidOperationException("В REALITY указан неверный short ID.");
            if (!string.IsNullOrWhiteSpace(spiderX) && !IsValidSpiderX(spiderX))
                throw new InvalidOperationException("В REALITY указан неверный spiderX.");

            var reality = new JsonObject
            {
                ["serverName"] = serverName,
                ["fingerprint"] = fingerprint,
                ["password"] = publicKey
            };
            if (!string.IsNullOrWhiteSpace(shortId))
                reality["shortId"] = shortId;
            if (!string.IsNullOrWhiteSpace(spiderX))
                reality["spiderX"] = spiderX;
            stream["realitySettings"] = reality;
        }
        else if (!security.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Неизвестный тип защиты транспорта.");
        }

        return stream;
    }

    private static Uri ParseUri(string link, string expectedScheme)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals(expectedScheme, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Ссылка сервера имеет неверный формат.");
        return uri;
    }

    private static string RequiredHost(Uri uri)
    {
        var host = NormalizeHost(uri.DnsSafeHost);
        if (string.IsNullOrWhiteSpace(host))
            throw new InvalidOperationException("В ссылке отсутствует адрес сервера.");
        return host;
    }

    private static string NormalizeHost(string value) =>
        value.Length > 1 && value[0] == '[' && value[^1] == ']'
            ? value[1..^1]
            : value;

    private static int RequiredPort(Uri uri)
    {
        if (uri.Port is < 1 or > 65535)
            throw new InvalidOperationException("В ссылке указан неверный порт сервера.");
        return uri.Port;
    }

    private static bool IsValidServerName(string value)
    {
        var host = NormalizeHost(value);
        if (host.Length is 0 or > 253 || host.Any(char.IsWhiteSpace) ||
            host.Any(char.IsControl))
            return false;

        return System.Net.IPAddress.TryParse(host, out _) ||
               Uri.CheckHostName(host) == UriHostNameType.Dns;
    }

    private static bool IsSupportedFingerprint(string value) =>
        value.ToLowerInvariant() is
            "chrome" or "firefox" or "safari" or "ios" or "android" or
            "edge" or "360" or "qq" or "random" or "randomized" or "randomizedalpn";

    private static bool IsValidRealityPublicKey(string value)
    {
        try
        {
            var normalized = value.Replace('-', '+').Replace('_', '/');
            normalized = normalized.PadRight(
                normalized.Length + ((4 - normalized.Length % 4) % 4), '=');
            return Convert.FromBase64String(normalized).Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool IsValidShortId(string value) =>
        value.Length <= 16 &&
        value.Length % 2 == 0 &&
        value.All(Uri.IsHexDigit);

    private static bool IsValidSpiderX(string value)
    {
        if (value.Length is 0 or > 2048 ||
            !value.StartsWith("/", StringComparison.Ordinal) ||
            value.StartsWith("//", StringComparison.Ordinal) ||
            value.Any(char.IsControl))
            return false;

        const string allowedPunctuation = "/?&=%-_.~:@+,;";
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (char.IsLetterOrDigit(character) || allowedPunctuation.Contains(character))
            {
                if (character != '%')
                    continue;

                if (index + 2 >= value.Length ||
                    !Uri.IsHexDigit(value[index + 1]) ||
                    !Uri.IsHexDigit(value[index + 2]))
                    return false;

                index += 2;
                continue;
            }

            return false;
        }

        return true;
    }

    private static bool IsPrivateHost(string host)
    {
        if (!System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var address))
            return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase);

        if (System.Net.IPAddress.IsLoopback(address) ||
            address.IsIPv6LinkLocal ||
            address.IsIPv6SiteLocal)
            return true;

        var bytes = address.GetAddressBytes();
        if (bytes.Length == 4)
            return bytes[0] == 10 ||
                   (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
                   (bytes[0] == 192 && bytes[1] == 168) ||
                   (bytes[0] == 169 && bytes[1] == 254);

        return bytes.Length == 16 && (bytes[0] & 0xFE) == 0xFC;
    }

    private static string? Query(Uri uri, string name)
    {
        var query = uri.Query.TrimStart('?');
        foreach (var item in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = item.Split('=', 2);
            if (Uri.UnescapeDataString(parts[0]).Equals(name, StringComparison.OrdinalIgnoreCase))
                return parts.Length == 2
                    ? Uri.UnescapeDataString(parts[1].Replace('+', ' '))
                    : string.Empty;
        }
        return null;
    }

    private static string DecodeBase64(string value)
    {
        var normalized = value.Trim().Replace('-', '+').Replace('_', '/').TrimEnd('=');
        normalized = normalized.PadRight(
            normalized.Length + ((4 - normalized.Length % 4) % 4), '=');

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(normalized));
        }
        catch (FormatException)
        {
            throw new InvalidOperationException("Не удалось декодировать параметры VPN-сервера.");
        }
    }

    private static string? JsonString(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }
}
