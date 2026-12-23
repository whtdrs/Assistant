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
    IReadOnlyList<WfpPolicyRule> Rules);

/// <summary>
/// Produces a deterministic, reviewable WFP policy matching Xray's allexceptlan
/// semantics, with endpoint-bound bootstrap exceptions.
/// This planner does not install filters or change network traffic.
/// </summary>
public static class WfpPolicyPlanBuilder
{
    private const byte BlockWeight = 1;
    private const byte LanPermitWeight = 2;
    private const byte TunnelPermitWeight = 3;
    private const byte SystemPermitWeight = 4;
    private const byte BootstrapPermitWeight = 5;
    private const ulong IsLoopbackFlag = 1;
    private const ulong IsReauthorizeFlag = 4;
    private const ulong Udp = (byte)VpnTransportProtocol.Udp;
    private const ulong IcmpV6 = 58;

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

    private static readonly byte[] Ipv6DiscoveryTypes =
        [130, 131, 132, 133, 134, 135, 136, 137, 143];

    public static WfpPolicyPlan Create(
        ulong tunnelLuid,
        string engineExecutablePath,
        VpnBootstrapEndpoint bootstrapEndpoint) =>
        CreateCore(tunnelLuid, engineExecutablePath, bootstrapEndpoint, includeTunnelPermits: true);

    /// <summary>
    /// Creates the persistent base policy before the VPN engine starts.
    /// No TUN LUID is needed because interface permits are installed separately
    /// after the broker verifies the tunnel and its default route.
    /// </summary>
    public static WfpPolicyPlan CreateBase(
        string engineExecutablePath,
        VpnBootstrapEndpoint bootstrapEndpoint) =>
        CreateCore(0, engineExecutablePath, bootstrapEndpoint, includeTunnelPermits: false);

    private static WfpPolicyPlan CreateCore(
        ulong tunnelLuid,
        string engineExecutablePath,
        VpnBootstrapEndpoint bootstrapEndpoint,
        bool includeTunnelPermits)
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

        var rules = new List<WfpPolicyRule>(96);
        foreach (var layer in Enum.GetValues<WfpAleLayer>())
        {
            var isIpv6 = layer is WfpAleLayer.AuthConnectV6 or WfpAleLayer.AuthRecvAcceptV6;
            var isConnect = layer is WfpAleLayer.AuthConnectV4 or WfpAleLayer.AuthConnectV6;
            var family = isIpv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
            var tunnelAddress = isIpv6 ? TunnelIpv6Address : TunnelIpv4Address;

            Add(layer, "loopback", "Permit loopback", WfpFilterAction.Permit,
                SystemPermitWeight,
                [new(WfpConditionField.Flags, WfpConditionMatch.AllSet, IsLoopbackFlag)],
                clearActionRight: false);

            if (includeTunnelPermits)
            {
                Add(layer, "tunnel", "Permit traffic through the verified VPN interface", WfpFilterAction.Permit,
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
                Add(layer, "tunnel-reauth", "Permit reauthorized traffic through the verified VPN interface",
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

            if (!isIpv6)
            {
                Add(layer, "dhcp", "Permit DHCP client traffic", WfpFilterAction.Permit,
                    SystemPermitWeight,
                    [
                        new(WfpConditionField.IpProtocol, NumericValue: Udp),
                        new(WfpConditionField.LocalPort, NumericValue: 68),
                        new(WfpConditionField.RemotePort, NumericValue: 67)
                    ],
                    clearActionRight: false);
            }
            else
            {
                var dhcpV6 = new List<WfpPolicyCondition>
                {
                    new(WfpConditionField.IpProtocol, NumericValue: Udp),
                    new(WfpConditionField.LocalPort, NumericValue: 546),
                    new(WfpConditionField.RemotePort, NumericValue: 547)
                };
                if (isConnect)
                {
                    dhcpV6.Add(new(WfpConditionField.RemoteAddress,
                        Address: DhcpV6Servers, PrefixLength: 128));
                }

                Add(layer, "dhcpv6", "Permit DHCPv6 client traffic", WfpFilterAction.Permit,
                    SystemPermitWeight, dhcpV6, clearActionRight: false);

                for (var index = 0; index < Ipv6DiscoveryTypes.Length; index++)
                {
                    var icmpType = Ipv6DiscoveryTypes[index];
                    Add(layer, $"ipv6-discovery-{index}",
                        $"Permit IPv6 control message type {icmpType}",
                        WfpFilterAction.Permit, SystemPermitWeight,
                        [
                            new(WfpConditionField.IpProtocol, NumericValue: IcmpV6),
                            new(WfpConditionField.LocalPort, NumericValue: icmpType),
                            new(WfpConditionField.RemotePort, NumericValue: 0)
                        ],
                        clearActionRight: false);
                }
            }

            if (bootstrapEndpoint.Address.AddressFamily == family)
            {
                var bootstrapConditions = new List<WfpPolicyCondition>
                {
                    new(WfpConditionField.ApplicationId,
                        TextValue: Path.GetFullPath(engineExecutablePath)),
                    new(WfpConditionField.RemoteAddress,
                        Address: bootstrapEndpoint.Address,
                        PrefixLength: bootstrapEndpoint.Address.GetAddressBytes().Length * 8)
                };
                if (bootstrapEndpoint.Protocol != VpnTransportProtocol.TcpAndUdp)
                {
                    bootstrapConditions.Add(new WfpPolicyCondition(
                        WfpConditionField.IpProtocol,
                        NumericValue: (ulong)bootstrapEndpoint.Protocol));
                }
                bootstrapConditions.Add(new WfpPolicyCondition(
                    WfpConditionField.RemotePort,
                    NumericValue: bootstrapEndpoint.Port));

                Add(layer, "bootstrap", "Permit VPN server bootstrap endpoint",
                    WfpFilterAction.Permit, BootstrapPermitWeight,
                    bootstrapConditions,
                    clearActionRight: false);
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
            rules.AsReadOnly());
    }
}
