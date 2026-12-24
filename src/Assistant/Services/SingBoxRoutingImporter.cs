using System.Text;
using System.Text.Json;

namespace Assistant.Services;

/// <summary>
/// Parses a deliberately narrow sing-box route subset into normalized, validated rules.
/// Unsupported routing semantics are rejected rather than silently discarded.
/// </summary>
public static class SingBoxRoutingImporter
{
    private const int MaximumConfigBytes = 2 * 1024 * 1024;
    private const int MaximumOutbounds = 64;
    private const int MaximumRules = 256;
    private const int MaximumValuesPerRule = 128;
    private const int MaximumTotalValues = 512;

    public static IReadOnlyList<VpnRoutingRule> Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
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

        if (!root.TryGetProperty("outbounds", out var outbounds) ||
            outbounds.ValueKind != JsonValueKind.Array ||
            outbounds.GetArrayLength() is 0 or > MaximumOutbounds)
            throw new InvalidOperationException("Для проверки маршрутов sing-box требуется от 1 до 64 outbounds.");

        if (!root.TryGetProperty("route", out var route) ||
            route.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("В sing-box JSON отсутствует объект route.");

        EnsureAllowedProperties(route, "rules", "final");
        var outboundKinds = ReadOutboundKinds(outbounds);

        if (!route.TryGetProperty("final", out var finalValue) ||
            finalValue.ValueKind != JsonValueKind.String ||
            !outboundKinds.TryGetValue(finalValue.GetString()!, out var finalKind) ||
            finalKind != OutboundKind.Proxy)
            throw new NotSupportedException(
                "Поддерживается только маршрут sing-box с proxy outbound по умолчанию.");

        // The current VPN profile model selects one subscription server and does not
        // retain named outbound identities. Accept only one proxy outbound so every
        // imported Proxy action unambiguously maps to the selected tunnel.
        if (outboundKinds.Count(pair => pair.Value == OutboundKind.Proxy) != 1)
            throw new NotSupportedException(
                "Импорт sing-box поддерживает только один proxy outbound: маршруты к нескольким прокси пока нельзя сохранить без изменения смысла.");

        if (!route.TryGetProperty("rules", out var rules) ||
            rules.ValueKind != JsonValueKind.Array ||
            rules.GetArrayLength() > MaximumRules)
            throw new InvalidOperationException("В sing-box route.rules должен быть массив не более чем из 256 правил.");

        var result = new List<VpnRoutingRule>();
        var totalValues = 0;
        foreach (var rule in rules.EnumerateArray())
        {
            if (rule.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Каждое sing-box route rule должно быть объектом.");

            EnsureAllowedProperties(rule,
                "action", "outbound", "domain", "domain_suffix",
                "domain_keyword", "ip_cidr", "process_name");

            if (!rule.TryGetProperty("action", out var action) || action.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException("В sing-box route rule отсутствует строковое поле action.");

            VpnRoutingAction destination;
            if (string.Equals(action.GetString(), "reject", StringComparison.Ordinal))
            {
                if (rule.TryGetProperty("outbound", out _))
                    throw new NotSupportedException("Для sing-box action=reject поле outbound не поддерживается.");
                destination = VpnRoutingAction.Block;
            }
            else if (string.Equals(action.GetString(), "route", StringComparison.Ordinal))
            {
                if (!rule.TryGetProperty("outbound", out var outbound) ||
                    outbound.ValueKind != JsonValueKind.String ||
                    !outboundKinds.TryGetValue(outbound.GetString()!, out var kind))
                    throw new NotSupportedException("Маршрут ссылается на неизвестный или неподдерживаемый outbound.");

                destination = kind switch
                {
                    OutboundKind.Direct => VpnRoutingAction.Direct,
                    OutboundKind.Proxy => VpnRoutingAction.Proxy,
                    OutboundKind.Block => VpnRoutingAction.Block,
                    _ => throw new NotSupportedException("Целевой outbound маршрута не поддерживается.")
                };
            }
            else
            {
                throw new NotSupportedException("Поддерживаются только sing-box route rules с action=route или action=reject.");
            }

            var matchFields = new[]
            {
                ("domain", VpnRoutingMatchType.Domain),
                ("domain_suffix", VpnRoutingMatchType.DomainSuffix),
                ("domain_keyword", VpnRoutingMatchType.DomainKeyword),
                ("ip_cidr", VpnRoutingMatchType.IpCidr),
                ("process_name", VpnRoutingMatchType.ProcessName)
            }.Where(field => rule.TryGetProperty(field.Item1, out _)).ToArray();

            if (matchFields.Length != 1)
                throw new NotSupportedException(
                    "Каждое импортируемое sing-box правило должно содержать ровно один поддерживаемый тип условия.");

            var (fieldName, matchType) = matchFields[0];
            var values = rule.GetProperty(fieldName);
            if (values.ValueKind != JsonValueKind.Array ||
                values.GetArrayLength() is 0 or > MaximumValuesPerRule)
                throw new InvalidOperationException(
                    $"Поле {fieldName} должно содержать от 1 до {MaximumValuesPerRule} значений.");

            totalValues += values.GetArrayLength();
            if (totalValues > MaximumTotalValues)
                throw new InvalidOperationException("Количество значений маршрутизации превышает лимит 512.");

            foreach (var item in values.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                    throw new InvalidOperationException($"Поле {fieldName} содержит нестроковое или пустое значение.");

                result.Add(VpnRoutingRule.Create(matchType, item.GetString()!, destination));
            }
        }

        return result.AsReadOnly();
    }

    private static Dictionary<string, OutboundKind> ReadOutboundKinds(JsonElement outbounds)
    {
        var result = new Dictionary<string, OutboundKind>(StringComparer.Ordinal);
        foreach (var outbound in outbounds.EnumerateArray())
        {
            if (outbound.ValueKind != JsonValueKind.Object ||
                !outbound.TryGetProperty("tag", out var tagValue) ||
                tagValue.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(tagValue.GetString()) ||
                !outbound.TryGetProperty("type", out var typeValue) ||
                typeValue.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException("Каждый outbound для маршрутизации должен иметь непустые tag и type.");

            var kind = typeValue.GetString() switch
            {
                "direct" => OutboundKind.Direct,
                "block" => OutboundKind.Block,
                "vless" or "vmess" or "trojan" or "shadowsocks" or "hysteria2" or "tuic" =>
                    OutboundKind.Proxy,
                _ => throw new NotSupportedException(
                    $"Outbound type «{typeValue.GetString()}» не поддерживается в импортируемых маршрутах.")
            };

            if (!result.TryAdd(tagValue.GetString()!, kind))
                throw new InvalidOperationException("В sing-box outbounds обнаружены повторяющиеся tag.");
        }

        return result;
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

    private static void EnsureAllowedProperties(JsonElement element, params string[] allowed)
    {
        var names = new HashSet<string>(allowed, StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!names.Contains(property.Name))
                throw new NotSupportedException(
                    $"Поле «{property.Name}» в правилах маршрутизации sing-box пока не поддерживается.");
        }
    }

    private enum OutboundKind
    {
        Direct,
        Proxy,
        Block
    }
}
