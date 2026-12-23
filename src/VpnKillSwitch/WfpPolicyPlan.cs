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
    string Name,
    WfpAleLayer Layer,
    WfpFilterAction Action,
    byte Weight,
    bool ClearActionRight,
    IReadOnlyList<WfpPolicyCondition> Conditions);

public sealed record WfpPolicyPlan(
    ulong TunnelLuid,
    string EngineExecutablePath,
    VpnBootstrapEndpoint BootstrapEndpoint,
    IReadOnlyList<WfpPolicyRule> Rules);

/// <summary>
/// Produces a deterministic, reviewable WFP policy matching Xray's allexceptlan
/// semantics, with a narrower endpoint-bound bootstrap exception.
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
    private const ulong Udp = (byte)VpnTransportProtocol.Udp;
    private const ulong IcmpV6 = 58;

    private static readonly IPAddress DhcpV6Servers =
        IPAddress.Parse("ff02::1:2");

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
        VpnBootstrapEndpoint bootstrapEndpoint)
    {
        if (tunnelLuid == 0)
            throw new ArgumentOutOfRangeException(nameof(tunnelLuid));

        if (string.IsNullOrWhiteSpace(engineExecutablePath) ||
            !Path.IsPathFullyQualified(engineExecutablePath) ||
            !string.Equals(Path.GetExtension(engineExecutablePath), ".exe",
                StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                "The VPN engine executable must be an absolute .exe path.",
                nameof(engineExecutablePath));

        ArgumentNullException.ThrowIfNull(bootstrapEndpoint);

        var rules = new List<WfpPolicyRule>(32);
        foreach (var layer in Enum.GetValues<WfpAleLayer>())
        {
            var isIpv6 = layer is WfpAleLayer.AuthConnectV6 or WfpAleLayer.AuthRecvAcceptV6;
            var isConnect = layer is WfpAleLayer.AuthConnectV4 or WfpAleLayer.AuthConnectV6;
            var family = isIpv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;

            Add(layer, "loopback", "Permit loopback", WfpFilterAction.Permit,
                SystemPermitWeight,
                [new(WfpConditionField.Flags, WfpConditionMatch.AllSet, IsLoopbackFlag)]);

            Add(layer, "tunnel", "Permit traffic through the VPN interface", WfpFilterAction.Permit,
                TunnelPermitWeight,
                [
                    new(WfpConditionField.LocalInterface, NumericValue: tunnelLuid),
                    new(isConnect ? WfpConditionField.NextHopInterface : WfpConditionField.ArrivalInterface,
                        NumericValue: tunnelLuid)
                ]);

            var lan = (isIpv6 ? Ipv6Lan : Ipv4Lan)
                .Select(prefix => new WfpPolicyCondition(
                    WfpConditionField.RemoteAddress,
                    Address: prefix.Address,
                    PrefixLength: prefix.PrefixLength))
                .ToArray();
            Add(layer, "lan", "Permit local-network destinations", WfpFilterAction.Permit,
                LanPermitWeight, lan);

            if (!isIpv6)
            {
                Add(layer, "dhcp", "Permit DHCP", WfpFilterAction.Permit,
                    SystemPermitWeight,
                    [
                        new(WfpConditionField.IpProtocol, NumericValue: Udp),
                        new(WfpConditionField.LocalPort, NumericValue: 68),
                        new(WfpConditionField.RemotePort, NumericValue: 67)
                    ]);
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
                Add(layer, "dhcpv6", "Permit DHCPv6", WfpFilterAction.Permit,
                    SystemPermitWeight, dhcpV6);

                var discovery = new List<WfpPolicyCondition>
                {
                    new(WfpConditionField.IpProtocol, NumericValue: IcmpV6)
                };
                discovery.AddRange(new[] { 130, 131, 132, 133, 134, 135, 136, 137, 143 }
                    .Select(type => new WfpPolicyCondition(
                        WfpConditionField.LocalPort, NumericValue: (ulong)type)));
                discovery.Add(new(WfpConditionField.RemotePort, NumericValue: 0));
                Add(layer, "ipv6-discovery", "Permit IPv6 neighbor and multicast discovery",
                    WfpFilterAction.Permit, SystemPermitWeight, discovery);
            }

            if (isConnect && bootstrapEndpoint.Address.AddressFamily == family)
            {
                Add(layer, "bootstrap", "Permit VPN server bootstrap endpoint",
                    WfpFilterAction.Permit, BootstrapPermitWeight,
                    [
                        new(WfpConditionField.ApplicationId, TextValue: Path.GetFullPath(engineExecutablePath)),
                        new(WfpConditionField.RemoteAddress,
                            Address: bootstrapEndpoint.Address, PrefixLength: bootstrapEndpoint.Address.GetAddressBytes().Length * 8),
                        new(WfpConditionField.IpProtocol, NumericValue: (ulong)bootstrapEndpoint.Protocol),
                        new(WfpConditionField.RemotePort, NumericValue: bootstrapEndpoint.Port)
                    ]);
            }

            Add(layer, "block-all", "Block traffic outside the VPN and explicit exceptions",
                WfpFilterAction.Block, BlockWeight, []);

            void Add(
                WfpAleLayer ruleLayer,
                string purpose,
                string name,
                WfpFilterAction action,
                byte weight,
                IReadOnlyList<WfpPolicyCondition> conditions)
            {
                rules.Add(new WfpPolicyRule(
                    WfpPolicyIdentity.GetFilterKey(ruleLayer, purpose),
                    name,
                    ruleLayer,
                    action,
                    weight,
                    ClearActionRight: false,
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
