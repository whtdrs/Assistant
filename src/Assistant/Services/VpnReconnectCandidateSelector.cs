namespace Assistant.Services;

/// <summary>Builds a safe, deterministic endpoint list for automatic VPN recovery.</summary>
public static class VpnReconnectCandidateSelector
{
    public static bool ContainsSubscriptionServer(
        IReadOnlyList<VpnServer> servers,
        VpnServer server,
        Guid subscriptionId)
    {
        ArgumentNullException.ThrowIfNull(servers);
        ArgumentNullException.ThrowIfNull(server);
        if (subscriptionId == Guid.Empty)
            return false;

        var fingerprint = VpnServerIdentity.CreateFingerprint(server.Address);
        return servers.Any(candidate => candidate is not null &&
            string.Equals(candidate.SourceSubscriptionId, subscriptionId.ToString("D"),
                StringComparison.OrdinalIgnoreCase) &&
            string.Equals(VpnServerIdentity.CreateFingerprint(candidate.Address), fingerprint,
                StringComparison.Ordinal));
    }

    public static bool IsSameSubscriptionEndpoint(VpnServer left, VpnServer right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        return !string.IsNullOrWhiteSpace(left.SourceSubscriptionId) &&
            string.Equals(left.SourceSubscriptionId, right.SourceSubscriptionId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(
                VpnServerIdentity.CreateFingerprint(left.Address),
                VpnServerIdentity.CreateFingerprint(right.Address),
                StringComparison.Ordinal);
    }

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
