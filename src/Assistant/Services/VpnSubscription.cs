using System.Text.Json.Serialization;

namespace Assistant.Services;

public sealed record VpnSubscription(
    Guid Id,
    string Name,
    string Address,
    string Format,
    DateTimeOffset AddedAt,
    DateTimeOffset? LastUpdatedAt = null,
    IReadOnlyList<VpnServer>? Servers = null)
{
    public bool IsPinned { get; init; } = true;
    public int SortOrder { get; init; }
    public bool HideServerSettings { get; init; }
    public bool AllowInsecureConnection { get; init; }
    public bool RoutingEnabled { get; init; }
    public bool IgnoreImportedRouting { get; init; }
    public string RoutingRuleProfileId { get; init; } = "ru-apps-direct";
    public string RoutingProcessNames { get; init; } = string.Empty;
    public IReadOnlyList<VpnRoutingRule> ImportedRoutingRules { get; init; } = Array.Empty<VpnRoutingRule>();
    public bool IsExpanded { get; set; }
    public long? TrafficUploadBytes { get; init; }
    public long? TrafficDownloadBytes { get; init; }
    public long? TrafficTotalBytes { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }

    [JsonIgnore]
    public long? TrafficUsedBytes => TrafficUploadBytes is { } upload && TrafficDownloadBytes is { } download
        ? (upload > long.MaxValue - download ? long.MaxValue : upload + download)
        : null;

    [JsonIgnore]
    public double? TrafficUsagePercent => TrafficUsedBytes is { } used && TrafficTotalBytes is > 0
        ? Math.Clamp((double)used / TrafficTotalBytes.Value * 100d, 0d, 100d)
        : null;

    [JsonIgnore]
    public string TrafficUsageLabel => TrafficUsedBytes is { } used && TrafficTotalBytes is { } total && total > 0
        ? $"Трафик: {FormatBytes(used)} / {FormatBytes(total)}"
        : TrafficUsedBytes is { } usedOnly
            ? $"Использовано: {FormatBytes(usedOnly)}"
            : "Данные о трафике недоступны";

    [JsonIgnore]
    public string TrafficUsageCompactLabel => TrafficUsedBytes is { } used
        ? $"{FormatTrafficBytes(used)} / {(TrafficTotalBytes is > 0 ? FormatTrafficBytes(TrafficTotalBytes.Value) : "∞")}"
        : string.Empty;

    [JsonIgnore]
    public string ExpiresCompactLabel => ExpiresAt is { } expiry
        ? $"Истекает: {expiry.ToLocalTime():dd.MM.yyyy}"
        : string.Empty;

    [JsonIgnore]
    public string ExpiresLabel => ExpiresAt is { } expiry
        ? $"Истекает {expiry.ToLocalTime():dd.MM.yyyy HH:mm}"
        : "Срок действия не указан";

    private static string FormatBytes(long bytes)
    {
        string[] units = { "Б", "КБ", "МБ", "ГБ", "ТБ" };
        var value = (double)Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.##} {units[unit]}";
    }

    private static string FormatTrafficBytes(long bytes)
    {
        var megabytes = Math.Max(0, bytes) / (1024d * 1024d);
        if (megabytes >= 1024d)
            return $"{megabytes / 1024d:0.##} ГБ";

        return $"{megabytes:0.##} МБ";
    }

    [JsonIgnore]
    public bool HasImportedRoutingRules => ImportedRoutingRules.Count > 0;

    [JsonIgnore]
    public string ImportedRoutingRulesLabel => $"Правил маршрутизации: {ImportedRoutingRules.Count}";

    [JsonIgnore]
    public bool IsEncrypted => Address.StartsWith("happ://crypt", StringComparison.OrdinalIgnoreCase) ||
                               Address.StartsWith("v2raytun://crypt/", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public int ServerCount => Servers?.Count ?? 0;

    [JsonIgnore]
    public string ServerCountLabel => $"Серверов: {ServerCount}";

    [JsonIgnore]
    public string LastUpdatedLabel => LastUpdatedAt is { } updated
        ? $"Обновлено {updated.ToLocalTime():dd.MM.yyyy HH:mm}"
        : "Ещё не обновлялась";
}

public sealed record VpnServer(
    string Name,
    string Address,
    string Protocol,
    string SourceSubscriptionId)
{
    [JsonIgnore]
    public string CountryCode => VpnServerCountry.GetCountryCode(Name) ?? string.Empty;

    [JsonIgnore]
    public string CountryFlag => VpnServerCountry.GetFlag(Name);

    [JsonIgnore]
    public string DisplayName => VpnServerCountry.GetDisplayName(Name);

    public int? LatencyMs { get; init; }
    public IReadOnlyList<int> LatencyHistoryMs { get; init; } = Array.Empty<int>();

    [JsonIgnore]
    public string LatencyHistoryLabel => LatencyHistoryMs.Count == 0
        ? "История задержки пока отсутствует"
        : "Последние измерения: " + string.Join(" · ", LatencyHistoryMs.TakeLast(10)
            .Select(value => value >= 0 ? $"{value} мс" : "нет ответа"));

    [JsonIgnore]
    public string LatencyLabel => LatencyMs is { } latency
        ? $"{latency} мс"
        : "—";

    [JsonIgnore]
    public string LatencyMethod => LatencyMs is null
        ? string.Empty
        : Protocol.Equals("hysteria2", StringComparison.OrdinalIgnoreCase) ||
          Protocol.Equals("hy2", StringComparison.OrdinalIgnoreCase) ||
          Protocol.Equals("tuic", StringComparison.OrdinalIgnoreCase)
            ? "ICMP"
            : "TCP";
}
