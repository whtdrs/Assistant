namespace Assistant.Vpn.KillSwitch;

/// <summary>
/// Stable ownership identifiers for Assistant's persistent WFP provider and policy filters.
/// These identifiers must not change after a release that can install filters.
/// </summary>
public static class WfpPolicyIdentity
{
    public const uint SchemaVersion = 1;
    public const uint ServiceCommandControlCode = 128;
    public const string ServiceInstallRelativePath = @"Assistant\VpnKillSwitch";
    public const string ServiceName = "AssistantVpnKillSwitch";

    public static readonly Guid ProviderKey =
        new("4B7D1E6A-0C4F-4F39-9C2A-6D8B1F7E5A01");

    public static readonly Guid SublayerKey =
        new("4B7D1E6A-0C4F-4F39-9C2A-6D8B1F7E5A02");

    public static readonly Guid Ipv4BlockFilterKey =
        new("4B7D1E6A-0C4F-4F39-9C2A-6D8B1F7E5A11");

    public static readonly Guid Ipv6BlockFilterKey =
        new("4B7D1E6A-0C4F-4F39-9C2A-6D8B1F7E5A12");

    public static readonly Guid Ipv4BootstrapAllowFilterKey =
        new("4B7D1E6A-0C4F-4F39-9C2A-6D8B1F7E5A13");

    public static readonly Guid Ipv6BootstrapAllowFilterKey =
        new("4B7D1E6A-0C4F-4F39-9C2A-6D8B1F7E5A14");

    public static Guid GetBlockFilterKey(bool isIpv6) =>
        isIpv6 ? Ipv6BlockFilterKey : Ipv4BlockFilterKey;

    public static Guid GetBootstrapAllowFilterKey(bool isIpv6) =>
        isIpv6 ? Ipv6BootstrapAllowFilterKey : Ipv4BootstrapAllowFilterKey;

    private static readonly string[] RulePurposes =
        new[] {
            "block-all", "tunnel", "tunnel-reauth", "loopback",
            "bootstrap", "bootstrap-tcp", "bootstrap-udp", "dhcp", "dhcpv6"
        }
            .Concat(Enumerable.Range(0, 6).Select(index => $"lan-v4-{index}"))
            .Concat(Enumerable.Range(0, 3).Select(index => $"lan-v6-{index}"))
            // Retain legacy keys for safe cleanup of pre-correction policies.
            .Concat(Enumerable.Range(0, 9).Select(index => $"ipv6-discovery-{index}"))
            .Concat(Enumerable.Range(0, 8).SelectMany(index => new[]
            {
                $"tunnel-v4-{index}",
                $"tunnel-v6-{index}",
                $"tunnel-reauth-v4-{index}",
                $"tunnel-reauth-v6-{index}"
            }))
            .ToArray();

    public static Guid GetFilterKey(WfpAleLayer layer, string purpose)
    {
        if (!Enum.IsDefined(layer) || !RulePurposes.Contains(purpose, StringComparer.Ordinal))
            throw new ArgumentOutOfRangeException(nameof(purpose), "Unknown Assistant WFP policy rule.");

        var material = System.Text.Encoding.UTF8.GetBytes(
            $"{ProviderKey:D}|{SchemaVersion}|{layer}|{purpose}");
        var hash = System.Security.Cryptography.SHA256.HashData(material);
        var bytes = hash[..16];
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }

    public static IReadOnlyCollection<Guid> GetAllOwnedFilterKeys()
    {
        var keys = new HashSet<Guid>
        {
            Ipv4BlockFilterKey,
            Ipv6BlockFilterKey,
            Ipv4BootstrapAllowFilterKey,
            Ipv6BootstrapAllowFilterKey
        };

        foreach (var layer in Enum.GetValues<WfpAleLayer>())
        foreach (var purpose in RulePurposes)
            keys.Add(GetFilterKey(layer, purpose));

        return Array.AsReadOnly(keys.ToArray());
    }

    public static IReadOnlyCollection<Guid> GetDynamicFilterKeys() =>
        Array.AsReadOnly(Enum.GetValues<WfpAleLayer>()
            .SelectMany(layer => new[]
            {
                GetFilterKey(layer, "tunnel"),
                GetFilterKey(layer, "tunnel-reauth")
            }.Concat(Enumerable.Range(0, 8).SelectMany(index => new[]
            {
                GetFilterKey(layer, $"tunnel-v4-{index}"),
                GetFilterKey(layer, $"tunnel-v6-{index}"),
                GetFilterKey(layer, $"tunnel-reauth-v4-{index}"),
                GetFilterKey(layer, $"tunnel-reauth-v6-{index}")
            })))
            .ToArray());

    public static IReadOnlyCollection<Guid> GetPersistentFilterKeys() =>
        Array.AsReadOnly(GetAllOwnedFilterKeys()
            .Where(key => !IsDynamicFilterKey(key))
            .ToArray());

    public static bool IsDynamicFilterKey(Guid filterKey) =>
        GetDynamicFilterKeys().Contains(filterKey);

    public static bool OwnsFilter(Guid filterKey) =>
        filterKey == Ipv4BlockFilterKey ||
        filterKey == Ipv6BlockFilterKey ||
        filterKey == Ipv4BootstrapAllowFilterKey ||
        filterKey == Ipv6BootstrapAllowFilterKey ||
        Enum.GetValues<WfpAleLayer>().Any(layer =>
            RulePurposes.Any(purpose => GetFilterKey(layer, purpose) == filterKey));
}
