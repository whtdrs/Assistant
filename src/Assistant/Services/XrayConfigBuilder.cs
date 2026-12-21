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

    public string BuildTunnelConfig(string serverProtocol, string serverAddress)
    {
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
                        ["dns"] = new JsonArray(JsonValue.Create("1.1.1.1"), JsonValue.Create("1.0.0.1")),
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

    private static JsonObject BuildVless(string link)
    {
        var uri = ParseUri(link, "vless");
        var userId = Uri.UnescapeDataString(uri.UserInfo);
        if (string.IsNullOrWhiteSpace(userId))
            throw new InvalidOperationException("В VLESS-ссылке отсутствует идентификатор пользователя.");

        var host = RequiredHost(uri);
        var security = Query(uri, "security") ?? "none";
        var encryption = Query(uri, "encryption") ?? "none";
        if (security.Equals("none", StringComparison.OrdinalIgnoreCase) &&
            encryption.Equals("none", StringComparison.OrdinalIgnoreCase) &&
            !IsPrivateHost(host))
            throw new InvalidOperationException(
                "Публичный VLESS-сервер без TLS или REALITY отклонён: соединение было бы незащищённым.");

        var flow = Query(uri, "flow");
        if (!string.IsNullOrWhiteSpace(flow) &&
            !security.Equals("tls", StringComparison.OrdinalIgnoreCase) &&
            !security.Equals("reality", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("VLESS flow требует TLS или REALITY.");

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

        var address = JsonString(root, "add");
        var id = JsonString(root, "id");
        var portText = JsonString(root, "port");
        if (string.IsNullOrWhiteSpace(address) || string.IsNullOrWhiteSpace(id) ||
            !int.TryParse(portText, out var port) || port is < 1 or > 65535)
            throw new InvalidOperationException("VMess-ссылка содержит неполные параметры сервера.");

        var settings = new JsonObject
        {
            ["address"] = address,
            ["port"] = port,
            ["id"] = id,
            ["security"] = JsonString(root, "scy") is { Length: > 0 } security
                ? security
                : "auto"
        };

        var transport = JsonString(root, "net") ?? "tcp";
        var tls = JsonString(root, "tls");
        var stream = BuildStreamSettings(
            transport, tls == "tls" ? "tls" : "none",
            JsonString(root, "sni") ?? address, JsonString(root, "fp"),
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

        if (uri is null || string.IsNullOrWhiteSpace(uri.Host))
            throw new InvalidOperationException("Не удалось разобрать Shadowsocks-ссылку.");

        var credentials = Uri.UnescapeDataString(uri.UserInfo);
        if (!credentials.Contains(':'))
            credentials = DecodeBase64(credentials);
        if (Query(uri, "plugin") is not null)
            throw new InvalidOperationException("Shadowsocks plugin-параметры пока не поддерживаются.");
        var separator = credentials.IndexOf(':');
        if (separator <= 0 || separator == credentials.Length - 1)
            throw new InvalidOperationException("Shadowsocks-ссылка не содержит метод шифрования и пароль.");

        var settings = new JsonObject
        {
            ["address"] = uri.Host,
            ["port"] = RequiredPort(uri),
            ["method"] = credentials[..separator],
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
            serverName = uri.Host;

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
                tls["serverName"] = serverName;
            if (!string.IsNullOrWhiteSpace(fingerprint))
                tls["fingerprint"] = fingerprint;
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
        if (string.IsNullOrWhiteSpace(uri.Host))
            throw new InvalidOperationException("В ссылке отсутствует адрес сервера.");
        return uri.Host;
    }

    private static int RequiredPort(Uri uri)
    {
        if (uri.Port is < 1 or > 65535)
            throw new InvalidOperationException("В ссылке указан неверный порт сервера.");
        return uri.Port;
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
