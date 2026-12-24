namespace Assistant.Services;

public interface IVpnEngine : IAsyncDisposable
{
    bool IsConnected { get; }

    event Action<string>? StatusChanged;

    Task ConnectAsync(VpnServer server, CancellationToken cancellationToken = default);

    Task DisconnectAsync();

    void ForgetSubscription(Guid subscriptionId);

    void ReconcileSubscriptionServers(Guid subscriptionId, IReadOnlyList<VpnServer> availableServers);

    void CancelPendingReconnect();
}
