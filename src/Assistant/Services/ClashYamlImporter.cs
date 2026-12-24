using System.IO;
using System.Globalization;
using System.Text;
using System.Text.Json;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Assistant.Services;

/// <summary>
/// Imports a constrained Clash YAML proxy list and a safe subset of direct/reject routing rules.
/// Proxy groups, rule providers, and proxy targets are rejected because their semantics
/// cannot be represented by the current normalized routing model.
/// </summary>
public static class ClashYamlImporter
{
    private const int MaximumConfigBytes = 2 * 1024 * 1024;
    private const int MaximumProxies = 64;

    public static IReadOnlyList<VpnServer> Parse(string yaml, string sourceId, bool allowRouting = false)
    {
        if (string.IsNullOrWhiteSpace(yaml))
            throw new InvalidOperationException("Clash YAML пуст.");

        if (Encoding.UTF8.GetByteCount(yaml) > MaximumConfigBytes)
            throw new InvalidOperationException("Clash YAML превышает 2 МБ.");

        var stream = new YamlStream();
        try
        {
            using var reader = new StringReader(yaml);
            stream.Load(reader);
        }
        catch (YamlException exception)
        {
            throw new InvalidOperationException(
                "Clash YAML содержит некорректную структуру или повторяющиеся ключи.", exception);
        }

        if (stream.Documents.Count != 1 ||
            stream.Documents[0].RootNode is not YamlMappingNode root)
            throw new InvalidOperationException("Clash YAML должен содержать один корневой объект.");

        var nodeCount = 0;
        EnsureSafeYamlStructure(root, depth: 0, ref nodeCount, new HashSet<YamlNode>(ReferenceEqualityComparer.Instance));

        // Do not flatten a Clash profile while silently discarding its routing semantics.
        // Proxy groups and rule providers affect which outbound is selected at runtime.
        if (GetNode(root, "rule-providers") is not null ||
            GetNode(root, "proxy-groups") is not null ||
            (!allowRouting && GetNode(root, "rules") is not null))
            throw new NotSupportedException(
                "Clash rule-providers и proxy-groups не поддерживаются: их семантику маршрутизации нельзя безопасно сохранить.");

        if (GetNode(root, "proxies") is not YamlSequenceNode proxies)
            throw new InvalidOperationException("В Clash YAML отсутствует массив proxies.");

        if (proxies.Children.Count is 0 or > MaximumProxies)
            throw new InvalidOperationException("Количество Clash proxies должно быть от 1 до 64.");

        var result = new List<VpnServer>();
        foreach (var item in proxies.Children)
        {
            if (item is not YamlMappingNode proxy)
                throw new InvalidOperationException("Каждый Clash proxy должен быть YAML-объектом.");

            var type = Required(proxy, "type").ToLowerInvariant();
            var link = type switch
            {
                "vless" => BuildVless(proxy),
                "vmess" => BuildVmess(proxy),
                "trojan" => BuildTrojan(proxy),
                "ss" or "shadowsocks" => BuildShadowsocks(proxy),
                "hysteria2" or "hy2" => BuildHysteria2(proxy),
                "tuic" => BuildTuic(proxy),
                _ => throw new NotSupportedException($"Clash-протокол «{type}» пока не поддерживается.")
            };

            var name = GetString(proxy, "name");
            if (string.IsNullOrWhiteSpace(name))
                name = $"{type.ToUpperInvariant()} · {Required(proxy, "server")}";

            result.Add(new VpnServer(name, link, type.ToUpperInvariant(), sourceId));
        }

        return result;
    }

    public static IReadOnlyList<VpnRoutingRule> ParseRoutingRules(string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml))
            throw new InvalidOperationException("Clash YAML пуст.");
        if (Encoding.UTF8.GetByteCount(yaml) > MaximumConfigBytes)
            throw new InvalidOperationException("Clash YAML превышает 2 МБ.");

        var stream = new YamlStream();
        try
        {
            using var reader = new StringReader(yaml);
            stream.Load(reader);
        }
        catch (YamlException exception)
        {
            throw new InvalidOperationException(
                "Clash YAML содержит некорректную структуру или повторяющиеся ключи.", exception);
        }

        if (stream.Documents.Count != 1 || stream.Documents[0].RootNode is not YamlMappingNode root)
            throw new InvalidOperationException("Clash YAML должен содержать один корневой объект.");

        var nodeCount = 0;
        EnsureSafeYamlStructure(root, depth: 0, ref nodeCount,
            new HashSet<YamlNode>(ReferenceEqualityComparer.Instance));

        if (GetNode(root, "rule-providers") is not null || GetNode(root, "proxy-groups") is not null)
            throw new NotSupportedException("Clash rule-providers и proxy-groups пока не поддерживаются.");

        var mode = GetString(root, "mode");
        if (mode is not null && !mode.Equals("rule", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Импорт правил Clash поддерживает только mode: rule.");

        var rulesNode = GetNode(root, "rules");
        if (rulesNode is null)
            return Array.Empty<VpnRoutingRule>();
        if (rulesNode is not YamlSequenceNode rules)
            throw new InvalidOperationException("Clash rules должен быть YAML-массивом.");
        if (rules.Children.Count > 256)
            throw new InvalidOperationException("Clash содержит более 256 правил маршрутизации.");
        if (rules.Children.Count == 0)
            return Array.Empty<VpnRoutingRule>();

        // The current runtime maps Proxy to the selected tunnel. Preserve Clash's
        // fallback only when the profile has one proxy and an explicit terminal MATCH
        // that targets that same proxy. Groups and multi-proxy selection are rejected.
        if (GetNode(root, "proxies") is not YamlSequenceNode proxies ||
            proxies.Children.Count != 1 ||
            proxies.Children[0] is not YamlMappingNode onlyProxy ||
            string.IsNullOrWhiteSpace(GetString(onlyProxy, "name")))
            throw new NotSupportedException(
                "Clash routing import requires exactly one named proxy so proxy targets can map to the selected VPN server.");

        var proxyName = GetString(onlyProxy, "name")!;
        var result = new List<VpnRoutingRule>();
        var hasTerminalMatch = false;

        for (var index = 0; index < rules.Children.Count; index++)
        {
            if (rules.Children[index] is not YamlScalarNode scalar || string.IsNullOrWhiteSpace(scalar.Value))
                throw new NotSupportedException("Поддерживаются только простые строковые Clash rules.");

            var parts = scalar.Value.Split(',');
            var ruleType = parts[0].Trim().ToUpperInvariant();
            if (ruleType == "MATCH")
            {
                if (index != rules.Children.Count - 1 ||
                    parts.Length != 2 ||
                    !parts[1].Trim().Equals(proxyName, StringComparison.OrdinalIgnoreCase))
                    throw new NotSupportedException(
                        "Последнее Clash rule должно быть MATCH с единственным proxy из подписки.");
                hasTerminalMatch = true;
                continue;
            }

            if (parts.Length != 3)
                throw new NotSupportedException("Clash rule должен иметь ровно три поля: тип, значение и цель.");

            var matchType = ruleType switch
            {
                "DOMAIN" => VpnRoutingMatchType.Domain,
                "DOMAIN-SUFFIX" => VpnRoutingMatchType.DomainSuffix,
                "DOMAIN-KEYWORD" => VpnRoutingMatchType.DomainKeyword,
                "IP-CIDR" or "IP-CIDR6" => VpnRoutingMatchType.IpCidr,
                "PROCESS-NAME" => VpnRoutingMatchType.ProcessName,
                _ => throw new NotSupportedException(
                    $"Clash rule type «{parts[0].Trim()}» пока не поддерживается.")
            };

            var target = parts[2].Trim();
            var action = target.ToUpperInvariant() switch
            {
                "DIRECT" => VpnRoutingAction.Direct,
                "REJECT" => VpnRoutingAction.Block,
                _ when target.Equals(proxyName, StringComparison.OrdinalIgnoreCase) => VpnRoutingAction.Proxy,
                _ => throw new NotSupportedException(
                    "Clash proxy target должен ссылаться на единственный proxy из подписки; группы и другие цели не поддерживаются.")
            };

            result.Add(VpnRoutingRule.Create(matchType, parts[1], action));
            if (result.Count > 512)
                throw new InvalidOperationException("Количество импортированных правил маршрутизации превышает лимит 512.");
        }

        if (!hasTerminalMatch)
            throw new NotSupportedException(
                "Clash routing import requires a terminal MATCH rule targeting the single imported proxy.");

        return result.AsReadOnly();
    }

    private static string BuildVless(YamlMappingNode proxy)
    {
        EnsureAllowed(proxy, "name", "type", "server", "port", "uuid", "network",
            "tls", "servername", "skip-cert-verify", "client-fingerprint", "alpn",
            "flow", "ws-opts", "grpc-opts", "reality-opts", "udp");
        EnsureUdp(proxy);

        var host = Required(proxy, "server");
        var port = RequiredPort(proxy);
        var uuid = Required(proxy, "uuid");
        if (!Guid.TryParse(uuid, out _))
            throw new InvalidOperationException("В Clash VLESS указан некорректный UUID.");

        var tls = GetBool(proxy, "tls");
        EnsureTlsVerification(proxy);
        if (!tls && (GetNode(proxy, "servername") is not null ||
                     GetNode(proxy, "client-fingerprint") is not null ||
                     GetNode(proxy, "alpn") is not null))
            throw new InvalidOperationException("VLESS SNI, fingerprint и ALPN требуют включённого TLS.");
        var realityNode = GetNode(proxy, "reality-opts");
        if (realityNode is not null && realityNode is not YamlMappingNode)
            throw new InvalidOperationException("Некорректный объект Clash reality-opts.");
        var reality = realityNode as YamlMappingNode;
        if (reality is not null && !tls)
            throw new InvalidOperationException("VLESS REALITY требует tls: true.");
        if (reality is not null &&
            ((GetString(proxy, "network") ?? "tcp").Equals("ws", StringComparison.OrdinalIgnoreCase) ||
             GetNode(proxy, "alpn") is not null))
            throw new NotSupportedException("Clash VLESS REALITY не поддерживает WebSocket или ALPN в этом импорте.");

        var query = new List<string> { "encryption=none" };
        if (reality is not null)
        {
            EnsureAllowed(reality, "public-key", "short-id", "spider-x");
            // Xray REALITY requires all three values. Reject incomplete Clash
            // entries during import instead of saving a link that can never connect.
            var serverName = Required(proxy, "servername");
            var fingerprint = Required(proxy, "client-fingerprint");
            var publicKey = Required(reality, "public-key");
            if (!IsValidServerName(serverName))
                throw new InvalidOperationException("В Clash VLESS REALITY указан некорректный servername.");
            if (!IsSupportedRealityFingerprint(fingerprint))
                throw new InvalidOperationException("В Clash VLESS REALITY указан неподдерживаемый client-fingerprint.");
            if (!IsValidRealityPublicKey(publicKey))
                throw new InvalidOperationException("В Clash VLESS REALITY указан некорректный public-key.");
            query.Add("security=reality");
            AddQuery(query, "sni", serverName);
            AddQuery(query, "fp", fingerprint);
            AddQuery(query, "pbk", publicKey);
            AddQuery(query, "sid", GetString(reality, "short-id"));
            AddQuery(query, "spx", GetString(reality, "spider-x"));
        }
        else if (tls)
        {
            query.Add("security=tls");
            AddQuery(query, "sni", GetString(proxy, "servername"));
            AddQuery(query, "fp", GetString(proxy, "client-fingerprint"));
            AddAlpn(query, proxy);
        }
        else
        {
            query.Add("security=none");
        }

        AddQuery(query, "flow", GetString(proxy, "flow"));
        AddTransport(query, proxy);
        return $"vless://{Escape(uuid)}@{FormatHost(host)}:{port}?{string.Join("&", query)}";
    }

    private static bool IsValidServerName(string value)
    {
        if (value.Length is 0 or > 253 || value.Any(char.IsWhiteSpace) ||
            value.Any(char.IsControl) || value.Contains('/') || value.Contains('@'))
            return false;

        return System.Net.IPAddress.TryParse(value, out _) ||
               Uri.CheckHostName(value) == UriHostNameType.Dns;
    }

    private static bool IsSupportedRealityFingerprint(string value) =>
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

    private static string BuildVmess(YamlMappingNode proxy)
    {
        EnsureAllowed(proxy, "name", "type", "server", "port", "uuid", "alterId",
            "cipher", "network", "tls", "servername", "skip-cert-verify",
            "client-fingerprint", "alpn", "ws-opts", "grpc-opts", "udp");
        EnsureUdp(proxy);
        EnsureTlsVerification(proxy);
        if (!GetBool(proxy, "tls") &&
            (GetNode(proxy, "servername") is not null ||
             GetNode(proxy, "client-fingerprint") is not null ||
             GetNode(proxy, "alpn") is not null))
            throw new InvalidOperationException("VMess SNI, fingerprint и ALPN требуют включённого TLS.");

        if (GetInt(proxy, "alterId", 0) != 0)
            throw new NotSupportedException("VMess alterId, отличный от 0, не поддерживается.");

        var host = Required(proxy, "server");
        var port = RequiredPort(proxy);
        var uuid = Required(proxy, "uuid");
        if (!Guid.TryParse(uuid, out _))
            throw new InvalidOperationException("В Clash VMess указан некорректный UUID.");

        var network = GetString(proxy, "network") ?? "tcp";
        var transport = GetTransport(proxy);
        var payload = new Dictionary<string, string>
        {
            ["add"] = host,
            ["port"] = port.ToString(CultureInfo.InvariantCulture),
            ["id"] = uuid,
            ["scy"] = GetString(proxy, "cipher") ?? "auto",
            ["net"] = network,
            ["tls"] = GetBool(proxy, "tls") ? "tls" : "none",
            ["sni"] = GetString(proxy, "servername") ?? host
        };
        var alpn = GetAlpn(proxy);
        if (alpn is not null)
            payload["alpn"] = alpn;

        if (GetString(proxy, "client-fingerprint") is { } fingerprint)
            payload["fp"] = fingerprint;
        if (transport.Host is { } wsHost)
            payload["host"] = wsHost;
        if (transport.Path is { } path)
            payload["path"] = path;
        if (transport.ServiceName is { } serviceName)
            payload["path"] = serviceName;
        if (transport.Authority is { } authority)
            payload["host"] = authority;

        var json = JsonSerializer.Serialize(payload);
        return "vmess://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    private static string BuildTrojan(YamlMappingNode proxy)
    {
        EnsureAllowed(proxy, "name", "type", "server", "port", "password",
            "network", "tls", "servername", "skip-cert-verify", "client-fingerprint",
            "alpn", "ws-opts", "grpc-opts", "udp");
        EnsureUdp(proxy);
        EnsureTlsVerification(proxy);

        if (!GetBool(proxy, "tls", true))
            throw new InvalidOperationException("Clash Trojan требует tls: true.");

        var host = Required(proxy, "server");
        var port = RequiredPort(proxy);
        var password = Required(proxy, "password");
        var query = new List<string> { "security=tls" };
        AddQuery(query, "sni", GetString(proxy, "servername") ?? host);
        AddQuery(query, "fp", GetString(proxy, "client-fingerprint"));
        AddAlpn(query, proxy);
        AddTransport(query, proxy);
        return $"trojan://{Escape(password)}@{FormatHost(host)}:{port}?{string.Join("&", query)}";
    }

    private static string BuildShadowsocks(YamlMappingNode proxy)
    {
        EnsureAllowed(proxy, "name", "type", "server", "port", "cipher", "password", "udp");
        EnsureUdp(proxy);

        var host = Required(proxy, "server");
        var port = RequiredPort(proxy);
        var cipher = Required(proxy, "cipher");
        var password = Required(proxy, "password");
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(cipher + ":" + password));
        return $"ss://{credentials}@{FormatHost(host)}:{port}";
    }

    private static string BuildHysteria2(YamlMappingNode proxy)
    {
        EnsureAllowed(proxy, "name", "type", "server", "port", "password",
            "sni", "servername", "tls", "skip-cert-verify", "alpn",
            "obfs", "obfs-password", "udp");
        EnsureUdp(proxy);
        EnsureTlsVerification(proxy);
        if (GetNode(proxy, "tls") is not null && !GetBool(proxy, "tls"))
            throw new InvalidOperationException("Clash Hysteria2 не может отключать TLS.");

        var host = Required(proxy, "server");
        var port = RequiredPort(proxy);
        var password = Required(proxy, "password");
        var query = new List<string>();
        AddQuery(query, "sni", GetString(proxy, "sni") ?? GetString(proxy, "servername") ?? host);
        AddAlpn(query, proxy);

        var obfs = GetString(proxy, "obfs");
        if (string.IsNullOrWhiteSpace(obfs) && GetNode(proxy, "obfs-password") is not null)
            throw new InvalidOperationException("Clash obfs-password указан без obfs.");
        if (!string.IsNullOrWhiteSpace(obfs))
        {
            if (!obfs.Equals("salamander", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("Поддерживается только salamander obfuscation для Hysteria2.");
            query.Add("obfs=salamander");
            AddQuery(query, "obfs-password", Required(proxy, "obfs-password"));
        }

        return $"hysteria2://{Escape(password)}@{FormatHost(host)}:{port}?{string.Join("&", query)}";
    }

    private static string BuildTuic(YamlMappingNode proxy)
    {
        EnsureAllowed(proxy, "name", "type", "server", "port", "uuid", "password",
            "sni", "servername", "tls", "skip-cert-verify", "alpn",
            "congestion-controller", "udp-relay-mode", "udp");
        EnsureUdp(proxy);
        EnsureTlsVerification(proxy);
        if (GetNode(proxy, "tls") is not null && !GetBool(proxy, "tls"))
            throw new InvalidOperationException("Clash TUIC не может отключать TLS.");

        var host = Required(proxy, "server");
        var port = RequiredPort(proxy);
        var uuid = Required(proxy, "uuid");
        if (!Guid.TryParse(uuid, out _))
            throw new InvalidOperationException("В Clash TUIC указан некорректный UUID.");

        var password = Required(proxy, "password");
        var query = new List<string>();
        AddQuery(query, "sni", GetString(proxy, "sni") ?? GetString(proxy, "servername") ?? host);
        AddAlpn(query, proxy);
        AddQuery(query, "congestion_control", GetString(proxy, "congestion-controller"));
        AddQuery(query, "udp_relay_mode", GetString(proxy, "udp-relay-mode"));
        return $"tuic://{uuid}:{Escape(password)}@{FormatHost(host)}:{port}?{string.Join("&", query)}";
    }

    private static void AddTransport(List<string> query, YamlMappingNode proxy)
    {
        var network = GetString(proxy, "network") ?? "tcp";
        EnsureTransportOptions(proxy, network);
        if (network.Equals("tcp", StringComparison.OrdinalIgnoreCase))
            return;

        if (network.Equals("ws", StringComparison.OrdinalIgnoreCase))
        {
            query.Add("type=ws");
            var wsNode = GetNode(proxy, "ws-opts");
            if (wsNode is not null && wsNode is not YamlMappingNode)
                throw new InvalidOperationException("Некорректный объект Clash ws-opts.");
            if (wsNode is YamlMappingNode ws)
            {
                EnsureAllowed(ws, "path", "headers");
                AddQuery(query, "path", GetString(ws, "path"));
                var headersNode = GetNode(ws, "headers");
                if (headersNode is not null && headersNode is not YamlMappingNode)
                    throw new InvalidOperationException("Некорректный объект Clash ws-opts.headers.");
                if (headersNode is YamlMappingNode headers)
                {
                    EnsureAllowed(headers, "Host", "host");
                    AddQuery(query, "host", GetString(headers, "Host") ?? GetString(headers, "host"));
                }
            }
            return;
        }

        if (network.Equals("grpc", StringComparison.OrdinalIgnoreCase))
        {
            query.Add("type=grpc");
            var grpcNode = GetNode(proxy, "grpc-opts");
            if (grpcNode is not null && grpcNode is not YamlMappingNode)
                throw new InvalidOperationException("Некорректный объект Clash grpc-opts.");
            if (grpcNode is YamlMappingNode grpc)
            {
                EnsureAllowed(grpc, "grpc-service-name", "grpc-authority");
                AddQuery(query, "serviceName", GetString(grpc, "grpc-service-name"));
                AddQuery(query, "authority", GetString(grpc, "grpc-authority"));
            }
            return;
        }

        throw new NotSupportedException($"Clash transport «{network}» пока не поддерживается.");
    }

    private static (string? Host, string? Path, string? ServiceName, string? Authority) GetTransport(
        YamlMappingNode proxy)
    {
        var network = GetString(proxy, "network") ?? "tcp";
        EnsureTransportOptions(proxy, network);
        if (network.Equals("tcp", StringComparison.OrdinalIgnoreCase))
            return (null, null, null, null);

        var wsNode = GetNode(proxy, "ws-opts");
        if (wsNode is not null && wsNode is not YamlMappingNode)
            throw new InvalidOperationException("Некорректный объект Clash ws-opts.");
        if (network.Equals("ws", StringComparison.OrdinalIgnoreCase) &&
            wsNode is YamlMappingNode ws)
        {
            EnsureAllowed(ws, "path", "headers");
            var headersNode = GetNode(ws, "headers");
            if (headersNode is not null && headersNode is not YamlMappingNode)
                throw new InvalidOperationException("Некорректный объект Clash ws-opts.headers.");
            var headers = headersNode as YamlMappingNode;
            if (headers is not null)
                EnsureAllowed(headers, "Host", "host");
            return (headers is null ? null : GetString(headers, "Host") ?? GetString(headers, "host"),
                GetString(ws, "path"), null, null);
        }

        var grpcNode = GetNode(proxy, "grpc-opts");
        if (grpcNode is not null && grpcNode is not YamlMappingNode)
            throw new InvalidOperationException("Некорректный объект Clash grpc-opts.");
        if (network.Equals("grpc", StringComparison.OrdinalIgnoreCase) &&
            grpcNode is YamlMappingNode grpc)
        {
            EnsureAllowed(grpc, "grpc-service-name", "grpc-authority");
            return (null, null, GetString(grpc, "grpc-service-name"), GetString(grpc, "grpc-authority"));
        }

        if (network.Equals("ws", StringComparison.OrdinalIgnoreCase) ||
            network.Equals("grpc", StringComparison.OrdinalIgnoreCase))
            return (null, null, null, null);

        throw new NotSupportedException($"Clash transport «{network}» пока не поддерживается.");
    }

    private static void EnsureTransportOptions(YamlMappingNode proxy, string network)
    {
        var hasWs = GetNode(proxy, "ws-opts") is not null;
        var hasGrpc = GetNode(proxy, "grpc-opts") is not null;
        if ((network.Equals("tcp", StringComparison.OrdinalIgnoreCase) && (hasWs || hasGrpc)) ||
            (network.Equals("ws", StringComparison.OrdinalIgnoreCase) && hasGrpc) ||
            (network.Equals("grpc", StringComparison.OrdinalIgnoreCase) && hasWs))
            throw new InvalidOperationException("Параметры Clash transport не соответствуют выбранному network.");
    }

    private static void EnsureTlsVerification(YamlMappingNode proxy)
    {
        if (GetBool(proxy, "skip-cert-verify"))
            throw new InvalidOperationException("Импорт отклонён: Clash отключает проверку TLS-сертификата.");
    }

    private static void EnsureUdp(YamlMappingNode proxy)
    {
        if (GetNode(proxy, "udp") is not null && !GetBool(proxy, "udp", true))
            throw new NotSupportedException("Прокси с отключённым UDP не поддерживается VPN-туннелем Assistant.");
    }

    private static void AddAlpn(List<string> query, YamlMappingNode proxy) =>
        AddQuery(query, "alpn", GetAlpn(proxy));

    private static string? GetAlpn(YamlMappingNode proxy)
    {
        var node = GetNode(proxy, "alpn");
        if (node is YamlScalarNode scalar)
            return string.IsNullOrWhiteSpace(scalar.Value) ? null : scalar.Value;
        if (node is YamlSequenceNode sequence)
        {
            var values = sequence.Children.OfType<YamlScalarNode>()
                .Select(x => x.Value)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .ToArray();
            if (values.Length != sequence.Children.Count)
                throw new InvalidOperationException("В Clash ALPN указан некорректный список.");
            return values.Length == 0 ? null : string.Join(",", values!);
        }
        if (node is not null)
            throw new InvalidOperationException("В Clash ALPN указан некорректный формат.");
        return null;
    }

    private static void AddQuery(List<string> query, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            query.Add(Uri.EscapeDataString(key) + "=" + Uri.EscapeDataString(value));
    }

    private static string Required(YamlMappingNode node, string key) =>
        GetString(node, key) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"В Clash proxy отсутствует поле {key}.");

    private static string? GetString(YamlMappingNode node, string key)
    {
        var value = GetNode(node, key);
        if (value is null)
            return null;
        return value is YamlScalarNode scalar
            ? scalar.Value
            : throw new InvalidOperationException($"В Clash-поле {key} ожидалось скалярное значение.");
    }

    private static bool GetBool(YamlMappingNode node, string key, bool fallback = false)
    {
        var scalar = GetNode(node, key);
        if (scalar is null)
            return fallback;
        if (scalar is not YamlScalarNode value ||
            !bool.TryParse(value.Value, out var parsed))
            throw new InvalidOperationException($"В Clash-поле {key} должно быть логическое значение.");
        return parsed;
    }

    private static int GetInt(YamlMappingNode node, string key, int fallback)
    {
        var scalar = GetNode(node, key);
        if (scalar is null)
            return fallback;
        if (scalar is not YamlScalarNode value ||
            !int.TryParse(value.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            throw new InvalidOperationException($"В Clash-поле {key} должно быть целым числом.");
        return parsed;
    }

    private static int RequiredPort(YamlMappingNode node)
    {
        if (!int.TryParse(GetString(node, "port"), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
            throw new InvalidOperationException("В Clash proxy указан некорректный порт.");
        return port;
    }

    private static YamlNode? GetNode(YamlMappingNode node, string key)
    {
        foreach (var pair in node.Children)
            if (pair.Key is YamlScalarNode scalar &&
                string.Equals(scalar.Value, key, StringComparison.Ordinal))
                return pair.Value;
        return null;
    }

    private const int MaximumYamlDepth = 32;
    private const int MaximumYamlNodes = 20_000;

    private static void EnsureSafeYamlStructure(
        YamlNode node,
        int depth,
        ref int nodeCount,
        HashSet<YamlNode> visited)
    {
        // YAML aliases can point back to an ancestor and form a cyclic object graph.
        // Track only the active recursion path: shared, non-cyclic aliases remain valid.
        if (!visited.Add(node))
            throw new NotSupportedException("Clash YAML contains a cyclic alias.");

        try
        {
            if (depth > MaximumYamlDepth || ++nodeCount > MaximumYamlNodes)
                throw new InvalidOperationException("Clash YAML превышает допустимую сложность структуры.");

            if (node is YamlMappingNode mapping)
            {
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var pair in mapping.Children)
                {
                    if (pair.Key is not YamlScalarNode key || key.Value is null)
                        throw new NotSupportedException("Clash YAML поддерживает только простые строковые ключи.");
                    if (!keys.Add(key.Value))
                        throw new InvalidOperationException($"Clash YAML содержит повторяющийся ключ «{key.Value}».");

                    EnsureSafeYamlStructure(pair.Value, depth + 1, ref nodeCount, visited);
                }
            }
            else if (node is YamlSequenceNode sequence)
            {
                foreach (var child in sequence.Children)
                    EnsureSafeYamlStructure(child, depth + 1, ref nodeCount, visited);
            }
        }
        finally
        {
            visited.Remove(node);
        }
    }

    private static void EnsureAllowed(YamlMappingNode node, params string[] allowed)
    {
        var allowedNames = new HashSet<string>(allowed, StringComparer.Ordinal);
        foreach (var pair in node.Children)
        {
            if (pair.Key is not YamlScalarNode key || key.Value is null ||
                !allowedNames.Contains(key.Value))
                throw new NotSupportedException("Clash YAML содержит неподдерживаемые параметры прокси.");
        }
    }

    private static string Escape(string value) => Uri.EscapeDataString(value);

    private static string FormatHost(string host)
    {
        if (host.Length > 253 || host.Any(char.IsWhiteSpace) || host.Any(char.IsControl) ||
            (!System.Net.IPAddress.TryParse(host, out _) &&
             Uri.CheckHostName(host) != UriHostNameType.Dns))
            throw new InvalidOperationException("В Clash proxy указан некорректный адрес сервера.");

        return System.Net.IPAddress.TryParse(host, out var address) &&
               address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? $"[{host}]"
            : host;
    }
}
