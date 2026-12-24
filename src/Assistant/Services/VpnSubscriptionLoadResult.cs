namespace Assistant.Services;

/// <summary>
/// Parsed subscription content. Routing rules are normalized and contain no raw
/// configuration fragments, so they can be validated again by the privileged broker.
/// </summary>
public sealed record VpnSubscriptionLoadResult(
    IReadOnlyList<VpnServer> Servers,
    IReadOnlyList<VpnRoutingRule> RoutingRules)
{
    public VpnSubscriptionMetadata? Metadata { get; init; }
}
