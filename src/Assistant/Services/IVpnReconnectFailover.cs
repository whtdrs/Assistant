namespace Assistant.Services;

/// <summary>
/// Optional engine capability for retrying other endpoints from the same subscription
/// when the active endpoint becomes unavailable.
/// </summary>
public interface IVpnReconnectFailover
{
    void SetReconnectFallbackServers(VpnServer primary, IReadOnlyList<VpnServer> fallbackServers);

    void CancelPendingReconnect();
}
