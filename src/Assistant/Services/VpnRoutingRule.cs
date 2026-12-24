using System.Globalization;
using System.Net;
using System.Text.Json.Serialization;

namespace Assistant.Services;

/// <summary>Supported match types for normalized, validated VPN routing rules.</summary>
public enum VpnRoutingMatchType
{
    Domain,
    DomainSuffix,
    DomainKeyword,
    IpCidr,
    ProcessName
}

/// <summary>Traffic destination selected by a normalized VPN routing rule.</summary>
public enum VpnRoutingAction
{
    Direct,
    Proxy,
    Block
}

/// <summary>
/// A single validated routing rule. Create rules through <see cref="Create"/> so
/// untrusted subscription input cannot introduce paths, wildcards, malformed CIDRs,
/// or unbounded values into the routing pipeline.
/// </summary>
public sealed record VpnRoutingRule
{
    public const int MaximumValueLength = 253;

    [JsonConstructor]
    public VpnRoutingRule(
        VpnRoutingMatchType matchType,
        string value,
        VpnRoutingAction action)
    {
        MatchType = matchType;
        Value = value;
        Action = action;
    }

    public VpnRoutingMatchType MatchType { get; }
    public string Value { get; }
    public VpnRoutingAction Action { get; }

    public static VpnRoutingRule Create(
        VpnRoutingMatchType matchType,
        string value,
        VpnRoutingAction action)
    {
        if (!Enum.IsDefined(matchType))
            throw new ArgumentOutOfRangeException(nameof(matchType));
        if (!Enum.IsDefined(action))
            throw new ArgumentOutOfRangeException(nameof(action));
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Значение правила маршрутизации не может быть пустым.", nameof(value));

        var trimmed = value.Trim();
        var normalized = matchType switch
        {
            VpnRoutingMatchType.Domain or VpnRoutingMatchType.DomainSuffix =>
                NormalizeDomain(trimmed),
            VpnRoutingMatchType.DomainKeyword =>
                NormalizeKeyword(trimmed),
            VpnRoutingMatchType.IpCidr =>
                NormalizeCidr(trimmed),
            VpnRoutingMatchType.ProcessName =>
                NormalizeProcessName(trimmed),
            _ => throw new ArgumentOutOfRangeException(nameof(matchType))
        };

        return new VpnRoutingRule(matchType, normalized, action);
    }

    private static string NormalizeDomain(string value)
    {
        // A single terminal dot is a valid absolute-DNS spelling. Multiple dots
        // are malformed and must not be silently collapsed into a different host.
        var domain = value.EndsWith(".", StringComparison.Ordinal) ? value[..^1] : value;
        if (domain.EndsWith(".", StringComparison.Ordinal) ||
            domain.Length is 0 or > MaximumValueLength ||
            domain.Contains('*') || domain.Contains('/') ||
            domain.Any(char.IsWhiteSpace) || domain.Any(char.IsControl))
            throw new ArgumentException("Указано недопустимое доменное имя.");

        try
        {
            var ascii = new IdnMapping().GetAscii(domain).ToLowerInvariant();
            if (ascii.Length > MaximumValueLength ||
                Uri.CheckHostName(ascii) != UriHostNameType.Dns)
                throw new ArgumentException("Указано недопустимое доменное имя.");
            return ascii;
        }
        catch (ArgumentException)
        {
            throw new ArgumentException("Указано недопустимое доменное имя.");
        }
    }

    private static string NormalizeKeyword(string value)
    {
        if (value.Length > MaximumValueLength ||
            value.Any(char.IsControl) ||
            value.Contains('*') || value.Contains('?') ||
            value.Contains('/') || value.Contains('\\'))
            throw new ArgumentException("Ключевое слово домена содержит недопустимые символы.");
        return value;
    }

    private static string NormalizeCidr(string value)
    {
        var separator = value.LastIndexOf('/');
        if (separator <= 0 || separator == value.Length - 1 ||
            !IPAddress.TryParse(value[..separator], out var address) ||
            !int.TryParse(value[(separator + 1)..], NumberStyles.None,
                CultureInfo.InvariantCulture, out var prefixLength))
            throw new ArgumentException("Указана некорректная IP-сеть в формате CIDR.");

        var maximumPrefix = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            ? 32
            : address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                ? 128
                : -1;
        if (maximumPrefix < 0 || prefixLength < 0 || prefixLength > maximumPrefix)
            throw new ArgumentException("Длина префикса IP-сети выходит за допустимые пределы.");

        return $"{address}/{prefixLength.ToString(CultureInfo.InvariantCulture)}";
    }

    private static string NormalizeProcessName(string value)
    {
        if (value.Length is 0 or > 128 ||
            !value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            value.Contains('/') || value.Contains('\\') ||
            value.Contains(':') || value.Contains('*') || value.Contains('?') ||
            value.Any(char.IsControl) || value is "." or "..")
            throw new ArgumentException("Укажите только имя исполняемого файла, например telegram.exe.");
        return value.ToLowerInvariant();
    }
}
