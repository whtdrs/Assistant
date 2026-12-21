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
    public int ServerCount => Servers?.Count ?? 0;
    public string ServerCountLabel => $"Серверов: {ServerCount}";
}

public sealed record VpnServer(
    string Name,
    string Address,
    string Protocol,
    string SourceSubscriptionId);
