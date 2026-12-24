using System.Text;
using System.Text.Json;

namespace Assistant.Services;

/// <summary>
/// Converts a deliberately small, audited subset of sing-box JSON outbounds
/// into share links consumed by the existing VPN engines. Configurations with a
/// route section are rejected by default; the subscription loader opts in only when
/// the separate strict routing importer can preserve the supported route subset.
/// Arbitrary sing-box configuration is never forwarded to the elevated broker.
/// </summary>
public static class SingBoxJsonImporter
{
    private const int MaximumConfigBytes = 2 * 1024 * 1024;
    private const int MaximumOutbounds = 64;

    public static IReadOnlyList<VpnServer> Parse(string json, string sourceId, bool allowRouting = false)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException("Конфигурация sing-box пуста.");

        if (Encoding.UTF8.GetByteCount(json) > MaximumConfigBytes)
            throw new InvalidOperationException("Конфигурация sing-box превышает 2 МБ.");

        using var document = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = 32
        });

        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Корень sing-box JSON должен быть объектом.");

        EnsureNoDuplicateProperties(root);

        // Importing only outbounds would change the behavior of configurations with routes.
        if (root.TryGetProperty("route", out _) && !allowRouting)
            throw new NotSupportedException(
                "Конфигурация sing-box содержит раздел route. Импорт маршрутизации ещё не поддерживается; конфигурация не была импортирована, чтобы не изменить её поведение.");

        if (!root.TryGetProperty("outbounds", out var outbounds) ||
            outbounds.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("В sing-box JSON отсутствует массив outbounds.");

        if (outbounds.GetArrayLength() is 0 or > MaximumOutbounds)
            throw new InvalidOperationException("Количество outbound в конфигурации должно быть от 1 до 64.");

        var servers = new List<VpnServer>();
        foreach (var outbound in outbounds.EnumerateArray())
        {
            if (outbound.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Каждый outbound должен быть JSON-объектом.");

            var type = RequiredString(outbound, "type").ToLowerInvariant();
            if (type is "direct" or "block" or "dns" or "selector" or "urltest" or "url-test")
                continue;

            var link = type switch
            {
                "vless" => BuildVless(outbound),
                "vmess" => BuildVmess(outbound),
                "trojan" => BuildTrojan(outbound),
                "shadowsocks" => BuildShadowsocks(outbound),
                "hysteria2" => BuildHysteria2(outbound),
                "tuic" => BuildTuic(outbound),
                _ => throw new NotSupportedException(
                    $"Тип outbound «{type}» из sing-box JSON пока не поддерживается.")
            };

            var name = OptionalString(outbound, "tag");
            if (string.IsNullOrWhiteSpace(name))
                name = $"{type.ToUpperInvariant()} · {GetServerHost(outbound)}";

            servers.Add(new VpnServer(name, link, type.ToUpperInvariant(), sourceId));
        }

        if (servers.Count == 0)
            throw new InvalidOperationException("В sing-box JSON не найдено поддерживаемых VPN-серверов.");

        return servers;
    }

    private static string BuildVless(JsonElement outbound)
    {
        EnsureAllowedProperties(outbound, "type", "tag", "server", "server_port", "uuid", "tls", "transport", "flow");
        EnsureTcpTransport(outbound);
        var host = RequiredHost(outbound);
        var port = RequiredPort(outbound);
        var uuid = RequiredString(outbound, "uuid");
        if (!Guid.TryParse(uuid, out _))
            throw new InvalidOperationException("В sing-box VLESS указан некорректный UUID.");

        var tls = ReadTls(outbound, required: false);
        var query = new List<string> { "encryption=none" };
        if (tls.Enabled)
        {
            query.Add("security=tls");
            query.Add("sni=" + EscapeQuery(tls.ServerName ?? host));
            if (tls.Alpn is not null) query.Add("alpn=" + EscapeQuery(tls.Alpn));
        }
        else
        {
            query.Add("security=none");
        }

        var flow = OptionalString(outbound, "flow");
        if (!string.IsNullOrWhiteSpace(flow))
        {
            if (!flow.Equals("xtls-rprx-vision", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("Этот VLESS flow пока не поддерживается.");
            query.Add("flow=" + EscapeQuery(flow));
        }

        return $"vless://{EscapeUserInfo(uuid)}@{FormatHost(host)}:{port}?{string.Join("&", query)}";
    }

    private static string BuildVmess(JsonElement outbound)
    {
        EnsureAllowedProperties(outbound, "type", "tag", "server", "server_port", "uuid", "tls", "transport", "security");
        EnsureTcpTransport(outbound);
        var host = RequiredHost(outbound);
        var port = RequiredPort(outbound);
        var uuid = RequiredString(outbound, "uuid");
        if (!Guid.TryParse(uuid, out _))
            throw new InvalidOperationException("В sing-box VMess указан некорректный UUID.");

        var tls = ReadTls(outbound, required: false);
        var method = OptionalString(outbound, "security") ?? "auto";
        if (method is not ("auto" or "none" or "zero" or "aes-128-gcm" or "chacha20-poly1305"))
            throw new NotSupportedException("Этот метод шифрования VMess пока не поддерживается.");

        var payload = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["add"] = host,
            ["port"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["id"] = uuid,
            ["scy"] = method,
            ["net"] = "tcp",
            ["tls"] = tls.Enabled ? "tls" : "none",
            ["sni"] = tls.ServerName ?? host
        });
        return "vmess://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
    }

    private static string BuildTrojan(JsonElement outbound)
    {
        EnsureAllowedProperties(outbound, "type", "tag", "server", "server_port", "password", "tls", "transport");
        EnsureTcpTransport(outbound);
        var host = RequiredHost(outbound);
        var port = RequiredPort(outbound);
        var password = RequiredString(outbound, "password");
        var tls = ReadTls(outbound, required: true);
        var query = new List<string> { "security=tls", "sni=" + EscapeQuery(tls.ServerName ?? host) };
        if (tls.Alpn is not null) query.Add("alpn=" + EscapeQuery(tls.Alpn));
        return $"trojan://{EscapeUserInfo(password)}@{FormatHost(host)}:{port}?{string.Join("&", query)}";
    }

    private static string BuildShadowsocks(JsonElement outbound)
    {
        EnsureAllowedProperties(outbound, "type", "tag", "server", "server_port", "method", "password", "transport");
        EnsureTcpTransport(outbound);
        var host = RequiredHost(outbound);
        var port = RequiredPort(outbound);
        var method = RequiredString(outbound, "method");
        var password = RequiredString(outbound, "password");
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(method + ":" + password));
        return $"ss://{credentials}@{FormatHost(host)}:{port}";
    }

    private static string BuildHysteria2(JsonElement outbound)
    {
        EnsureAllowedProperties(outbound, "type", "tag", "server", "server_port", "password", "tls", "obfs");
        var host = RequiredHost(outbound);
        var port = RequiredPort(outbound);
        var password = RequiredString(outbound, "password");
        var tls = ReadTls(outbound, required: true);
        var query = new List<string> { "sni=" + EscapeQuery(tls.ServerName ?? host) };
        if (tls.Alpn is not null) query.Add("alpn=" + EscapeQuery(tls.Alpn));

        if (outbound.TryGetProperty("obfs", out var obfs))
        {
            if (obfs.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Некорректный объект Hysteria2 obfs.");
            EnsureAllowedProperties(obfs, "type", "password");
            var obfsType = RequiredString(obfs, "type");
            if (!obfsType.Equals("salamander", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("Поддерживается только salamander obfuscation для Hysteria2.");
            query.Add("obfs=salamander");
            query.Add("obfs-password=" + EscapeQuery(RequiredString(obfs, "password")));
        }

        return $"hysteria2://{EscapeUserInfo(password)}@{FormatHost(host)}:{port}?{string.Join("&", query)}";
    }

    private static string BuildTuic(JsonElement outbound)
    {
        EnsureAllowedProperties(outbound, "type", "tag", "server", "server_port", "uuid", "password", "tls", "congestion_control", "udp_relay_mode");
        var host = RequiredHost(outbound);
        var port = RequiredPort(outbound);
        var uuid = RequiredString(outbound, "uuid");
        var password = RequiredString(outbound, "password");
        if (!Guid.TryParse(uuid, out _))
            throw new InvalidOperationException("В sing-box TUIC указан некорректный UUID.");

        var tls = ReadTls(outbound, required: true);
        var query = new List<string> { "sni=" + EscapeQuery(tls.ServerName ?? host) };
        if (tls.Alpn is not null) query.Add("alpn=" + EscapeQuery(tls.Alpn));

        var congestion = OptionalString(outbound, "congestion_control");
        if (!string.IsNullOrWhiteSpace(congestion))
            query.Add("congestion_control=" + EscapeQuery(congestion));

        var relay = OptionalString(outbound, "udp_relay_mode");
        if (!string.IsNullOrWhiteSpace(relay))
            query.Add("udp_relay_mode=" + EscapeQuery(relay));

        return $"tuic://{uuid}:{EscapeUserInfo(password)}@{FormatHost(host)}:{port}?{string.Join("&", query)}";
    }

    private static (bool Enabled, string? ServerName, string? Alpn) ReadTls(
        JsonElement outbound, bool required)
    {
        if (!outbound.TryGetProperty("tls", out var tls))
        {
            if (required)
                throw new InvalidOperationException("Для этого outbound обязателен включённый TLS.");
            return (false, null, null);
        }

        if (tls.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Поле TLS должно быть JSON-объектом.");

        EnsureAllowedProperties(tls, "enabled", "server_name", "alpn", "insecure");
        if (!tls.TryGetProperty("enabled", out var enabledValue) ||
            enabledValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidOperationException("В TLS-поле enabled должно быть логическим значением.");

        if (tls.TryGetProperty("insecure", out var insecure))
        {
            if (insecure.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidOperationException("В TLS-поле insecure должно быть логическим значением.");
            if (insecure.ValueKind == JsonValueKind.True)
                throw new InvalidOperationException("Импорт отклонён: отключена проверка TLS-сертификата.");
        }

        var enabled = enabledValue.ValueKind == JsonValueKind.True;
        if (!enabled)
        {
            if (required)
                throw new InvalidOperationException("Для этого outbound обязателен включённый TLS.");
            if (tls.TryGetProperty("server_name", out _) || tls.TryGetProperty("alpn", out _))
                throw new InvalidOperationException("TLS server_name и ALPN заданы при отключённом TLS.");
            return (false, null, null);
        }

        var serverName = OptionalString(tls, "server_name");
        string? alpn = null;
        if (tls.TryGetProperty("alpn", out var alpnValue))
        {
            if (alpnValue.ValueKind == JsonValueKind.String)
                alpn = alpnValue.GetString();
            else if (alpnValue.ValueKind == JsonValueKind.Array)
            {
                var protocols = alpnValue.EnumerateArray()
                    .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : null)
                    .ToArray();
                if (protocols.Length == 0 || protocols.Any(string.IsNullOrWhiteSpace))
                    throw new InvalidOperationException("В TLS ALPN указан некорректный список.");
                alpn = string.Join(",", protocols!);
            }
            else
                throw new InvalidOperationException("В TLS ALPN указан некорректный формат.");
        }

        return (true, serverName, alpn);
    }

    private static void EnsureTcpTransport(JsonElement outbound)
    {
        if (!outbound.TryGetProperty("transport", out var transport))
            return;

        if (transport.ValueKind != JsonValueKind.Object)
            throw new NotSupportedException("Некорректный объект transport в sing-box JSON.");

        EnsureAllowedProperties(transport, "type");
        if (!string.Equals(OptionalString(transport, "type"), "tcp", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException(
                "Этот транспорт sing-box нельзя безопасно преобразовать в поддерживаемую ссылку. Используйте TCP outbound.");
    }

    private static string RequiredHost(JsonElement outbound)
    {
        var host = RequiredString(outbound, "server");
        if (host.Length > 253 || host.Any(char.IsWhiteSpace) ||
            host.Any(char.IsControl) ||
            (!System.Net.IPAddress.TryParse(host, out _) &&
             Uri.CheckHostName(host) != UriHostNameType.Dns))
            throw new InvalidOperationException("В outbound указан некорректный адрес сервера.");
        return host;
    }

    private static int RequiredPort(JsonElement outbound)
    {
        if (!outbound.TryGetProperty("server_port", out var value) ||
            !value.TryGetInt32(out var port) || port is < 1 or > 65535)
            throw new InvalidOperationException("В outbound указан некорректный порт сервера.");
        return port;
    }

    private static string GetServerHost(JsonElement outbound) =>
        OptionalString(outbound, "server") ?? "server";

    private static string RequiredString(JsonElement element, string property)
    {
        var value = OptionalString(element, property);
        return !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"В outbound отсутствует обязательное поле {property}.");
    }

    private static string? OptionalString(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static string EscapeUserInfo(string value) => Uri.EscapeDataString(value);
    private static string EscapeQuery(string value) => Uri.EscapeDataString(value);
    private static string FormatHost(string host) =>
        System.Net.IPAddress.TryParse(host, out var address) && address.AddressFamily ==
            System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{host}]" : host;

    private static void EnsureAllowedProperties(JsonElement element, params string[] allowed)
    {
        var allowedNames = new HashSet<string>(allowed, StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!allowedNames.Contains(property.Name))
                throw new NotSupportedException(
                    $"Поле «{property.Name}» в sing-box JSON пока не поддерживается безопасным импортом.");
        }
    }

    private static void EnsureNoDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new InvalidOperationException("JSON содержит повторяющиеся имена полей.");
                EnsureNoDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                EnsureNoDuplicateProperties(item);
        }
    }
}
