using System.Net;
using System.Net.Sockets;

namespace Assistant.Vpn.KillSwitch;

public enum WfpAleLayer
{
    AuthConnectV4,
    AuthConnectV6,
    AuthRecvAcceptV4,
    AuthRecvAcceptV6
}

public enum WfpFilterAction
{
    Permit,
    Block
}

public enum WfpConditionField
{
    Flags,
    LocalInterface,
    NextHopInterface,
    ArrivalInterface,
    LocalAddress,
    IpProtocol,
    LocalPort,
    RemotePort,
    RemoteAddress,
    ApplicationId
}

public enum WfpConditionMatch
{
    Equal,
    AllSet
}

public sealed record WfpPolicyCondition(
    WfpConditionField Field,
    WfpConditionMatch Match = WfpConditionMatch.Equal,
    ulong NumericValue = 0,
    IPAddress? Address = null,
    int PrefixLength = 0,
    string? TextValue = null);

public sealed record WfpPolicyRule(
    Guid Key,
    string Purpose,
    string Name,
    WfpAleLayer Layer,
    WfpFilterAction Action,
    byte Weight,
    bool ClearActionRight,
    bool Persistent,
    IReadOnlyList<WfpPolicyCondition> Conditions);

public sealed record WfpPolicyPlan(
    ulong TunnelLuid,
    string EngineExecutablePath,
    VpnBootstrapEndpoint BootstrapEndpoint,
    IReadOnlyList<WfpPolicyRule> Rules)
{
    public IReadOnlyList<IPAddress> TunnelAddresses { get; init; } = Array.Empty<IPAddress>();
}

/// <summary>
/// Produces a deterministic, reviewable WFP policy matching Xray's allexceptlan
/// semantics, with endpoint-bound bootstrap exceptions.
/// This planner does not install filters or change network traffic.
/// </summary>
public static class WfpPolicyPlanBuilder
{
    private static bool IsUnusableTunnelAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address) ||
            address.Equals(IPAddress.Any) ||
            address.Equals(IPAddress.IPv6Any) ||
            address.IsIPv6Multicast ||
            address.IsIPv6LinkLocal ||
            address.IsIPv6SiteLocal ||
            address.IsIPv4MappedToIPv6)
            return true;

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.ScopeId != 0;

        if (address.AddressFamily != AddressFamily.InterNetwork)
            return true;

        var bytes = address.GetAddressBytes();
        return bytes[0] is 0 or >= 224 ||
               (bytes[0] == 169 && bytes[1] == 254);
    }

    private const byte BlockWeight = 1;
    private const byte LanPermitWeight = 2;
    private const byte TunnelPermitWeight = 3;
    private const byte SystemPermitWeight = 4;
    private const byte BootstrapPermitWeight = 5;
    private const ulong IsLoopbackFlag = 1;
    private const ulong IsReauthorizeFlag = 4;
    private const ulong Udp = (byte)VpnTransportProtocol.Udp;

    private static readonly IPAddress DhcpV6Servers = IPAddress.Parse("ff02::1:2");
    private static readonly IPAddress TunnelIpv4Address = IPAddress.Parse("172.19.0.1");
    private static readonly IPAddress TunnelIpv6Address = IPAddress.Parse("fdfe:dcba:9876::1");

    private static readonly (IPAddress Address, int PrefixLength)[] Ipv4Lan =
    [
        (IPAddress.Parse("10.0.0.0"), 8),
        (IPAddress.Parse("172.16.0.0"), 12),
        (IPAddress.Parse("192.168.0.0"), 16),
        (IPAddress.Parse("169.254.0.0"), 16),
        (IPAddress.Parse("224.0.0.0"), 4),
        (IPAddress.Parse("255.255.255.255"), 32)
    ];

    private static readonly (IPAddress Address, int PrefixLength)[] Ipv6Lan =
    [
        (IPAddress.Parse("fc00::"), 7),
        (IPAddress.Parse("fe80::"), 10),
        (IPAddress.Parse("ff00::"), 8)
    ];

    public static WfpPolicyPlan Create(
        ulong tunnelLuid,
        string engineExecutablePath,
        VpnBootstrapEndpoint bootstrapEndpoint,
        IEnumerable<IPAddress>? tunnelAddresses = null) =>
        CreateCore(tunnelLuid, engineExecutablePath, bootstrapEndpoint, includeTunnelPermits: true,
            tunnelAddresses?.ToArray());

    /// <summary>
    /// Creates the persistent base policy before the VPN engine starts.
    /// No TUN LUID is needed because interface permits are installed separately
    /// after the broker verifies the tunnel and its default route.
    /// </summary>
    public static WfpPolicyPlan CreateBase(
        string engineExecutablePath,
        VpnBootstrapEndpoint bootstrapEndpoint) =>
        CreateCore(0, engineExecutablePath, bootstrapEndpoint, includeTunnelPermits: false, null);

    private static WfpPolicyPlan CreateCore(
        ulong tunnelLuid,
        string engineExecutablePath,
        VpnBootstrapEndpoint bootstrapEndpoint,
        bool includeTunnelPermits,
        IReadOnlyList<IPAddress>? requestedTunnelAddresses)
    {
        if (includeTunnelPermits && tunnelLuid == 0)
            throw new ArgumentOutOfRangeException(nameof(tunnelLuid));

        if (string.IsNullOrWhiteSpace(engineExecutablePath) ||
            !Path.IsPathFullyQualified(engineExecutablePath) ||
            !string.Equals(Path.GetExtension(engineExecutablePath), ".exe",
                StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                "The VPN engine executable must be an absolute .exe path.",
                nameof(engineExecutablePath));

        ArgumentNullException.ThrowIfNull(bootstrapEndpoint);

        var tunnelAddresses = includeTunnelPermits
            ? (requestedTunnelAddresses ?? new[] { TunnelIpv4Address, TunnelIpv6Address })
                .Distinct()
                .OrderBy(address => address.AddressFamily)
                .ThenBy(address => address.ToString(), StringComparer.Ordinal)
                .ToArray()
            : Array.Empty<IPAddress>();
        if (includeTunnelPermits &&
            (tunnelAddresses.Length is < 1 or > 16 ||
             tunnelAddresses.Count(address => address.AddressFamily == AddressFamily.InterNetwork) > 8 ||
             tunnelAddresses.Count(address => address.AddressFamily == AddressFamily.InterNetworkV6) > 8 ||
             !tunnelAddresses.Any(address => address.AddressFamily == AddressFamily.InterNetwork) ||
             tunnelAddresses.Any(IsUnusableTunnelAddress)))
            throw new ArgumentException("The verified tunnel must have one to sixteen usable unicast addresses.", nameof(requestedTunnelAddresses));

        var useLegacyTunnelKeys = tunnelAddresses.SequenceEqual(
            new[] { TunnelIpv4Address, TunnelIpv6Address });
        var rules = new List<WfpPolicyRule>(96);
        foreach (var layer in Enum.GetValues<WfpAleLayer>())
        {
            var isIpv6 = layer is WfpAleLayer.AuthConnectV6 or WfpAleLayer.AuthRecvAcceptV6;
            var isConnect = layer is WfpAleLayer.AuthConnectV4 or WfpAleLayer.AuthConnectV6;
            var family = isIpv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
            var familyTunnelAddresses = tunnelAddresses
                .Where(address => address.AddressFamily == family)
                .ToArray();

            Add(layer, "loopback", "Permit loopback", WfpFilterAction.Permit,
                SystemPermitWeight,
                [new(WfpConditionField.Flags, WfpConditionMatch.AllSet, IsLoopbackFlag)],
                clearActionRight: false);

            if (includeTunnelPermits)
            {
                for (var addressIndex = 0; addressIndex < familyTunnelAddresses.Length; addressIndex++)
                {
                    var tunnelAddress = familyTunnelAddresses[addressIndex];
                    var addressPurpose = useLegacyTunnelKeys
                        ? string.Empty
                        : $"-{(isIpv6 ? "v6" : "v4")}-{addressIndex}";
                    var tunnelPurpose = useLegacyTunnelKeys ? "tunnel" : "tunnel" + addressPurpose;
                    var reauthPurpose = useLegacyTunnelKeys ? "tunnel-reauth" : "tunnel-reauth" + addressPurpose;

                    Add(layer, tunnelPurpose, "Permit traffic through the verified VPN interface", WfpFilterAction.Permit,
                        TunnelPermitWeight,
                        [
                            new(WfpConditionField.LocalInterface, NumericValue: tunnelLuid),
                            new(WfpConditionField.LocalAddress, Address: tunnelAddress,
                                PrefixLength: tunnelAddress.GetAddressBytes().Length * 8),
                            new(isConnect ? WfpConditionField.NextHopInterface : WfpConditionField.ArrivalInterface,
                                NumericValue: tunnelLuid)
                        ],
                        clearActionRight: false,
                        persistent: false);

                    // ALE interface metadata is direction-asymmetric during flow reauthorization:
                    // outbound flows have ArrivalInterface (not NextHopInterface) on response packets,
                    // while inbound flows have NextHopInterface (not ArrivalInterface). Match only
                    // reauthorization traffic on the opposite interface field.
                    Add(layer, reauthPurpose, "Permit reauthorized traffic through the verified VPN interface",
                        WfpFilterAction.Permit, TunnelPermitWeight,
                        [
                            new(WfpConditionField.LocalInterface, NumericValue: tunnelLuid),
                            new(WfpConditionField.LocalAddress, Address: tunnelAddress,
                                PrefixLength: tunnelAddress.GetAddressBytes().Length * 8),
                            new(isConnect ? WfpConditionField.ArrivalInterface : WfpConditionField.NextHopInterface,
                                NumericValue: tunnelLuid),
                            new(WfpConditionField.Flags, WfpConditionMatch.AllSet, IsReauthorizeFlag)
                        ],
                        clearActionRight: false,
                        persistent: false);
                }
            }

            var lanPrefixes = isIpv6 ? Ipv6Lan : Ipv4Lan;
            for (var index = 0; index < lanPrefixes.Length; index++)
            {
                var prefix = lanPrefixes[index];
                var purpose = $"lan-{(isIpv6 ? "v6" : "v4")}-{index}";
                Add(layer, purpose, $"Permit local-network prefix {prefix.Address}/{prefix.PrefixLength}",
                    WfpFilterAction.Permit, LanPermitWeight,
                    [
                        new(WfpConditionField.RemoteAddress,
                            Address: prefix.Address,
                            PrefixLength: prefix.PrefixLength)
                    ],
                    clearActionRight: false);
            }

            if (!isIpv6 && isConnect)
            {
                // DHCP replies belong to the stateful flow created by the client
                // request. Do not create a separate inbound exception for UDP 67/68.
                Add(layer, "dhcp", "Permit DHCP client request", WfpFilterAction.Permit,
                    SystemPermitWeight,
                    [
                        new(WfpConditionField.IpProtocol, NumericValue: Udp),
                        new(WfpConditionField.LocalPort, NumericValue: 68),
                        new(WfpConditionField.RemotePort, NumericValue: 67),
                        new(WfpConditionField.RemoteAddress,
                            Address: IPAddress.Broadcast, PrefixLength: 32)
                    ],
                    clearActionRight: false);
            }
            else if (isConnect)
            {
                // DHCPv6 is an outbound client exchange. The reply belongs to the
                // stateful ALE flow created by the request, so no broad inbound
                // port-547 exception is needed.
                Add(layer, "dhcpv6", "Permit DHCPv6 client request", WfpFilterAction.Permit,
                    SystemPermitWeight,
                    [
                        new(WfpConditionField.IpProtocol, NumericValue: Udp),
                        new(WfpConditionField.LocalPort, NumericValue: 546),
                        new(WfpConditionField.RemotePort, NumericValue: 547),
                        new(WfpConditionField.RemoteAddress,
                            Address: DhcpV6Servers, PrefixLength: 128)
                    ],
                    clearActionRight: false);
            }

            // Neighbor Discovery uses link-local and multicast IPv6 destinations.
            // Those are already covered by the explicit fe80::/10 and ff00::/8
            // LAN-prefix permits above. ALE_AUTH_* layers do not expose ICMP_TYPE;
            // do not model ICMP message types as transport ports.

            if (isConnect && bootstrapEndpoint.Address.AddressFamily == family)
            {
                // Responses to an outbound bootstrap connection are authorized by
                // the stateful ALE flow. Only the outbound connect layer needs an
                // application-bound exception; adding a receive/accept exception
                // would also permit unsolicited inbound connections to the engine.
                var protocols = bootstrapEndpoint.Protocol == VpnTransportProtocol.TcpAndUdp
                    ? new[] { VpnTransportProtocol.Tcp, VpnTransportProtocol.Udp }
                    : new[] { bootstrapEndpoint.Protocol };

                foreach (var protocol in protocols)
                {
                    var purpose = protocol == VpnTransportProtocol.Tcp
                        ? "bootstrap-tcp"
                        : "bootstrap-udp";
                    Add(layer, purpose, $"Permit VPN server {protocol} bootstrap endpoint",
                        WfpFilterAction.Permit, BootstrapPermitWeight,
                        [
                            new(WfpConditionField.ApplicationId,
                                TextValue: Path.GetFullPath(engineExecutablePath)),
                            new(WfpConditionField.RemoteAddress,
                                Address: bootstrapEndpoint.Address,
                                PrefixLength: bootstrapEndpoint.Address.GetAddressBytes().Length * 8),
                            new(WfpConditionField.IpProtocol, NumericValue: (ulong)protocol),
                            new(WfpConditionField.RemotePort, NumericValue: bootstrapEndpoint.Port)
                        ],
                        clearActionRight: false);
                }
            }

            Add(layer, "block-all", "Block traffic outside the VPN and explicit exceptions",
                WfpFilterAction.Block, BlockWeight, [], clearActionRight: false);

            void Add(
                WfpAleLayer ruleLayer,
                string purpose,
                string name,
                WfpFilterAction action,
                byte weight,
                IReadOnlyList<WfpPolicyCondition> conditions,
                bool clearActionRight,
                bool persistent = true)
            {
                rules.Add(new WfpPolicyRule(
                    WfpPolicyIdentity.GetFilterKey(ruleLayer, purpose),
                    purpose,
                    name,
                    ruleLayer,
                    action,
                    weight,
                    clearActionRight,
                    persistent,
                    conditions));
            }
        }

        return new WfpPolicyPlan(
            tunnelLuid,
            Path.GetFullPath(engineExecutablePath),
            bootstrapEndpoint,
            rules.AsReadOnly())
        {
            TunnelAddresses = Array.AsReadOnly(tunnelAddresses)
        };
    }
}
