namespace Assistant.Services;

/// <summary>Builds a safe, deterministic endpoint list for automatic VPN recovery.</summary>
public static class VpnReconnectCandidateSelector
{
    public static IReadOnlyList<VpnServer> Select(
        VpnServer primary,
        IReadOnlyList<VpnServer> fallbackServers)
    {
        ArgumentNullException.ThrowIfNull(primary);
        ArgumentNullException.ThrowIfNull(fallbackServers);

        var sourceId = primary.SourceSubscriptionId;
        if (string.IsNullOrWhiteSpace(sourceId))
            return new[] { primary };

        return new[] { primary }.Concat(fallbackServers
                .Where(candidate => candidate is not null &&
                    string.Equals(candidate.SourceSubscriptionId, sourceId, StringComparison.OrdinalIgnoreCase))
                .OrderBy(candidate => candidate.LatencyMs is > 0 ? 0 : 1)
                .ThenBy(candidate => candidate.LatencyMs ?? int.MaxValue))
            .GroupBy(candidate => VpnServerIdentity.CreateFingerprint(candidate.Address), StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();
    }
}
